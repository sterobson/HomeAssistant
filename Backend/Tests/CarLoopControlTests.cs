using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-04, 13:31-14:15: with no zones the Auto plan force-exported the battery at 12p, the Hypervolt in Super Eco read the export as
/// solar and started the car, the controller saw the car and stopped the export, the car stopped within seconds, and the plan exported again.
/// A charge running with no dispatch was also priced as Octopus's, so the planner answered several of those starts with a grid charge at
/// the day rate. Everything here uses fakes: nothing writes to Home Assistant, the inverter or the charger.
/// </summary>
[TestClass]
public sealed class CarLoopControlTests
{
    private static readonly DateTimeOffset HalfPastOne = new(2026, 12, 4, 13, 30, 0, TimeSpan.Zero);

    private static DateTimeOffset At(int hour, int minute) => new(2026, 12, 4, hour, minute, 0, TimeSpan.Zero);

    internal sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new();
        public IHomeBattery Battery { get; } = Substitute.For<IHomeBattery>();
        public ICarCharger Car { get; } = Substitute.For<ICarCharger>();
        public IScheduler Scheduler { get; } = Substitute.For<IScheduler>();
        public IDeviceSettingsPersistenceService Settings { get; } = Substitute.For<IDeviceSettingsPersistenceService>();
        public IAutoPlanService Plans { get; }
        public IBatteryDecisionApiClient Decisions { get; } = Substitute.For<IBatteryDecisionApiClient>();
        public IVppEventSource Vpp { get; } = Substitute.For<IVppEventSource>();
        public IHaContext Ha { get; } = Substitute.For<IHaContext>();
        public DeviceSettingsDto Held { get; } = new() { Battery = new BatterySettingsDto { UsageBoosts = [] } };
        public List<BatteryState> Sent { get; } = [];

        /// <summary>The decisions the controller posted (each is flushed in the background, so wait for them).</summary>
        public List<BatteryDecisionDto> Posted { get; } = [];
        public BatteryState Current { get; set; } = BatteryState.NormalTOU;
        public double Soc { get; set; } = 70;
        public double CarAmps { get; set; }

        /// <summary>When the charger last reported (null: unknown, so its reading is taken as fresh, as for a house without the sensors).</summary>
        public DateTimeOffset? CarLastReported { get; set; }

        /// <summary>What the inverter's live power says (null: unreadable). The house load is solar + import - export - battery charge.</summary>
        public LivePowerReading? Live { get; set; }

        /// <summary>The house drawing this much, all of it imported, with the battery idle.</summary>
        public void MeterShows(double watts) => Live = new LivePowerReading(0, 0, watts, 0);

        public BatteryControlService Sut { get; }
        public IRemoteExport? Remote { get; }

        /// <param name="realPlans">The real <see cref="AutoPlanService"/> (the planner as it runs), otherwise a fake whose plan the test sets.</param>
        public Rig(DateTimeOffset now, bool realPlans, IPowerDownExport? powerDown = null, IHappyHours? happyHours = null,
            Func<TimeProvider, IRemoteExport>? remoteExport = null, Func<ICarCharger, TimeProvider, ICarSolarSoak>? carSoak = null,
            Func<TimeProvider, ICarChargerVppPause>? carPause = null, IPowerDownBaselines? baselines = null)
        {
            if (remoteExport != null)
            {
                Remote = remoteExport(Time);
            }

            Settings.GetSettingsAsync().Returns(_ => Task.FromResult(Held));
            if (realPlans)
            {
                ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
                sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
                Plans = new AutoPlanService(sunlight, Substitute.For<IEnergyHistoryApiClient>(),
                    new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
                    Ha, Settings, new WebSynchronisationConfiguration(), Time, Substitute.For<ILogger<AutoPlanService>>(), happyHours: happyHours);
            }
            else
            {
                Plans = Substitute.For<IAutoPlanService>();
                AutoProjection projection = new([], new AutoPlan([], 0), now);
                Plans.GetProjectionAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>()).Returns(projection);
                Plans.LatestProjection.Returns(projection);
            }

            ServiceCollection services = new();
            services.AddSingleton(Scheduler);
            services.AddSingleton(Battery);
            services.AddSingleton(Car);
            services.AddSingleton(Substitute.For<IElectricityMeter>());
            services.AddSingleton(Substitute.For<ILogger<BatteryControlService>>());
            services.AddSingleton(Substitute.For<IBatteryRulesPersistenceService>());
            services.AddSingleton(Substitute.For<IElectricityRatesReader>());
            services.AddSingleton(Settings);
            services.AddSingleton(Substitute.For<IGracefulShutdownService>());
            services.AddSingleton(Vpp);
            services.AddSingleton(Decisions);
            services.AddSingleton(Plans);
            if (powerDown != null)
            {
                services.AddSingleton(powerDown);
            }

            if (happyHours != null)
            {
                services.AddSingleton(happyHours);
            }

            if (Remote != null)
            {
                services.AddSingleton(Remote);
            }

            if (carSoak != null)
            {
                services.AddSingleton(carSoak(Car, Time));
            }

            if (carPause != null)
            {
                services.AddSingleton(carPause(Time));
            }

            if (baselines != null)
            {
                services.AddSingleton(baselines);
            }

            services.AddSingleton(new WebSynchronisationConfiguration { HouseId = "TEST" });
            services.AddSingleton(Time);
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton<BatteryControlService>();
            ServiceProvider provider = services.BuildServiceProvider();
            Time.SetSpecificDateTime(now);

            Battery.CurrentChargePercent.Returns(_ => (double?)Soc);
            Battery.GetHomeBatteryState().Returns(_ => Current);
            Battery.BatteryCapacitykWh.Returns(20.4);
            Battery.MaximumExportRateW.Returns(3680);
            Battery.When(b => b.SetHomeBatteryState(Arg.Any<BatteryState>())).Do(call =>
            {
                Sent.Add(call.Arg<BatteryState>());
                Current = call.Arg<BatteryState>();
            });
            Car.ChargerCurrent.Returns(_ => (double?)CarAmps);
            Car.LastReportedAt.Returns(_ => CarLastReported);
            Battery.LivePower.Returns(_ => Live);
            Decisions.PostPlanAsync(Arg.Any<string>(), Arg.Any<BatteryPlanDto>()).Returns(true);
            Decisions.PostDecisionsAsync(Arg.Any<string>(), Arg.Any<List<BatteryDecisionDto>>()).Returns(call =>
            {
                lock (Posted)
                {
                    Posted.AddRange(call.Arg<List<BatteryDecisionDto>>());
                }

                return Task.FromResult(true);
            });

            Sut = provider.GetRequiredService<BatteryControlService>();
            Sut.MarkAsInitialized();

            // No zones: the outside-zones default is Auto, as for the owner on 2026-12-04.
            Sut.SetCurrentRules(new BatteryZoneRules { DefaultBehaviour = BatteryDefaultBehaviour.Auto, DefaultAutoMinPercent = 20 });

            // Intelligent Octopus Go: 7.6p from 23:30 to 05:30, 35.6p between, export 12p.
            Sut.SetCachedPricingSlots(
            [
                new PricingSlot { TimeMinutes = 0, ImportPrice = 7.6, ExportPrice = 12 },
                new PricingSlot { TimeMinutes = 330, ImportPrice = 35.6, ExportPrice = 12 },
                new PricingSlot { TimeMinutes = 1410, ImportPrice = 7.6, ExportPrice = 12 },
            ]);
        }

        public void PlanSays(AutoAction action) =>
            Plans.GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>())
                .Returns(new AutoPlan([new PlannedSlot(Time.GetUtcNow(), 0.5, action, 10, 10, 0, 0.5, 0, 1, 0, 0, action == AutoAction.Export ? "Exporting at 12.0p" : "Self-use")], 0));

        public void CarIs(bool? plugged, string? mode)
        {
            Car.IsPluggedIn.Returns(plugged);
            Car.ChargeMode.Returns(mode);
        }

        /// <summary>An Octopus dispatching sensor carrying these planned windows (the real plan reads them through the HA context).</summary>
        public void Dispatches(params (DateTimeOffset Start, DateTimeOffset End)[] windows)
        {
            const string id = "binary_sensor.octopus_energy_a_1234_intelligent_dispatching";
            string json = JsonSerializer.Serialize(new
            {
                planned_dispatches = windows.Select(w => new { start = w.Start.ToString("O"), end = w.End.ToString("O") }),
            });
            Ha.GetState(id).Returns(new EntityState { EntityId = id, State = "off", AttributesJson = JsonDocument.Parse(json).RootElement });
            Ha.GetAllEntities().Returns([new Entity(Ha, id)]);
        }

        public async Task<BatteryState> PassAtAsync(DateTimeOffset at, string trigger = "test")
        {
            Time.SetSpecificDateTime(at);
            await Sut.SetBatteryState(trigger);
            return Current;
        }
    }

    // ===================================================================================================================
    // Fix 1: a running charge is not a dispatch, so it is never answered with a grid charge at the day rate
    // ===================================================================================================================

    [TestMethod]
    public async Task ACarDrawing7A_AtTheDayRate_WithADispatchLater_StopsTheBattery_AndNeverChargesItFromTheGrid()
    {
        Rig rig = new(HalfPastOne, realPlans: true);
        rig.CarAmps = 7;

        // 35.6p now, a 7.6p dispatch at 15:30 (2026-12-04: the dispatch moved away; the car start was answered with ForceCharging).
        rig.Dispatches((At(15, 30), At(18, 0)));
        await rig.PassAtAsync(HalfPastOne);
        await rig.PassAtAsync(HalfPastOne.AddSeconds(30));
        await rig.PassAtAsync(HalfPastOne.AddMinutes(2));

        rig.Sent.ShouldNotContain(BatteryState.ForceCharging);
        rig.Sent.ShouldNotContain(BatteryState.ForceDischarging);
        rig.Current.ShouldBe(BatteryState.Stopped);
    }

    [TestMethod]
    public async Task ACarDrawingCurrent_WithADispatchCoveringNow_MayStillTakeTheCheapCharge()
    {
        // The other side: a real dispatch under way at 7.6p is Octopus's, and the plan may charge the battery in it, as it did at 12:00.
        Rig rig = new(HalfPastOne, realPlans: true);
        rig.CarAmps = 28;
        rig.Soc = 25;
        rig.Dispatches((At(13, 0), At(14, 30)));
        rig.Sut.SetCachedPricingSlots(
        [
            new PricingSlot { TimeMinutes = 0, ImportPrice = 7.6, ExportPrice = 12 },
            new PricingSlot { TimeMinutes = 330, ImportPrice = 35.6, ExportPrice = 12 },
            new PricingSlot { TimeMinutes = 780, ImportPrice = 7.6, ExportPrice = 12 },
            new PricingSlot { TimeMinutes = 870, ImportPrice = 35.6, ExportPrice = 12 },
            new PricingSlot { TimeMinutes = 1410, ImportPrice = 7.6, ExportPrice = 12 },
        ]);

        await rig.PassAtAsync(HalfPastOne);

        (await rig.Plans.GetPlanAsync(new AutoPlanRequest(HalfPastOne, 25, AutoAction.SelfUse, 20, [new PricePoint(At(0, 0), 7.6, 12), new PricePoint(At(5, 30), 35.6, 12), new PricePoint(At(13, 0), 7.6, 12), new PricePoint(At(14, 30), 35.6, 12)],
            [], _ => new SlotRule.Free(), true, 20.4, 3680, 5, 8), force: true))!.First!.Reason.ShouldContain("Octopus");
    }

    // ===================================================================================================================
    // Fix 2: no forced export into a car whose charger follows surplus
    // ===================================================================================================================

    [TestMethod]
    public async Task PluggedInAndInSuperEco_APlanThatWouldExport_GivesSelfUse_AndDoesNotFlipWhenTheCarCurrentRises()
    {
        Rig rig = new(HalfPastOne, realPlans: false);
        rig.Sut.Start();
        rig.PlanSays(AutoAction.Export);
        rig.CarIs(plugged: true, mode: "Super Eco");

        (await rig.PassAtAsync(HalfPastOne)).ShouldBe(BatteryState.NormalTOU);
        await rig.Plans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => r.CarAbsorbsExport), Arg.Any<bool>());

        // The car starts for a few seconds (as Super Eco did on 2026-12-04): the battery is never sent to export, and never flips.
        rig.CarAmps = 7;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(2));
        await rig.PassAtAsync(HalfPastOne.AddSeconds(5));
        rig.CarAmps = 0;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(8));
        await rig.PassAtAsync(HalfPastOne.AddSeconds(20));

        rig.Sent.ShouldBeEmpty();
        rig.Current.ShouldBe(BatteryState.NormalTOU);
    }

    [TestMethod]
    [DataRow(true, "Boost")]
    [DataRow(false, "Super Eco")]
    [DataRow(false, "Eco")]
    [DataRow(null, "Super Eco")]
    [DataRow(true, null)]
    [DataRow(true, "")]
    [DataRow(true, "Unknown mode")]
    public async Task InBoost_Unplugged_OrWithNothingReadable_TheBatteryExportsAsBefore(bool? plugged, string? mode)
    {
        Rig rig = new(HalfPastOne, realPlans: false);
        rig.PlanSays(AutoAction.Export);
        rig.CarIs(plugged, mode);

        (await rig.PassAtAsync(HalfPastOne)).ShouldBe(BatteryState.ForceDischarging);
        await rig.Plans.Received().GetPlanAsync(Arg.Is<AutoPlanRequest>(r => !r.CarAbsorbsExport), Arg.Any<bool>());
    }

    [TestMethod]
    public async Task AHouseWithoutTheEntities_BehavesExactlyAsBefore()
    {
        // The substitute charger answers null for a sensor it has not got, and "" for a select.
        Rig rig = new(HalfPastOne, realPlans: false);
        rig.PlanSays(AutoAction.Export);

        (await rig.PassAtAsync(HalfPastOne)).ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task InsideAVppExportEvent_ThePluggedInSuperEcoCarDoesNotStopTheDischarge()
    {
        // The event's discharge stands: the car's charging is paused instead (VppCarPause).
        Rig rig = new(HalfPastOne, realPlans: false);
        VppEvent evt = new(At(13, 0), At(14, 0), VppEventDirection.Export, false);
        rig.Vpp.NextEvent(Arg.Any<DateTimeOffset>()).Returns(evt);
        rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([evt]);
        rig.Soc = 80;
        rig.PlanSays(AutoAction.Export);
        rig.CarIs(true, "Super Eco");

        (await rig.PassAtAsync(HalfPastOne)).ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public void ThePlanner_DropsExportAndFeedIn_OnlyInAFreeSlotOutsideAnEvent()
    {
        AutoSlot Slot(SlotRule rule, bool vpp) =>
            new(HalfPastOne, 0.5, 35.6, 12, 0, 0.5, vpp, false, rule, CarAbsorbsExport: true);

        // A free slot at a price that would export: self-use, and the reason says why.
        AutoPlan free = AutoPlanner.Plan([Slot(new SlotRule.Free(), false), .. Enumerable.Range(1, 40).Select(i => new AutoSlot(HalfPastOne.AddMinutes(30 * i), 0.5, 7.6, 12, 0, 0.5, false, false, new SlotRule.Free(), CarAbsorbsExport: true))],
            new AutoBattery(20.4, 4.08, 5, 8, 3.68), 18);
        free.Slots.ShouldAllBe(s => s.Action != AutoAction.Export && s.Action != AutoAction.FeedIn);

        // A manual export zone still exports (the owner's rule), and so does a VPP event.
        AutoPlan manual = AutoPlanner.Plan([Slot(new SlotRule.ExportTo(4.08), false)], new AutoBattery(20.4, 4.08, 5, 8, 3.68), 18);
        manual.First!.Action.ShouldBe(AutoAction.Export);
        AutoPlan vpp = AutoPlanner.Plan([Slot(new SlotRule.Free(), true)], new AutoBattery(20.4, 4.08, 5, 8, 3.68), 18);
        vpp.First!.Action.ShouldBe(AutoAction.Export);
    }

    [TestMethod]
    public void SuperEcoAndEco_FollowSurplus_BoostAndTheUnknownDoNot()
    {
        CarSurplusMode.FollowsSurplus("Super Eco").ShouldBeTrue();
        CarSurplusMode.FollowsSurplus("super_eco").ShouldBeTrue();
        CarSurplusMode.FollowsSurplus(" Eco ").ShouldBeTrue();
        CarSurplusMode.FollowsSurplus("Boost").ShouldBeFalse();
        CarSurplusMode.FollowsSurplus("").ShouldBeFalse();
        CarSurplusMode.FollowsSurplus(null).ShouldBeFalse();
        CarSurplusMode.AbsorbsExport(true, "Super Eco").ShouldBeTrue();
        CarSurplusMode.AbsorbsExport(null, "Super Eco").ShouldBeFalse();
        CarSurplusMode.AbsorbsExport(false, "Super Eco").ShouldBeFalse();
    }

    // ===================================================================================================================
    // Fix 3: a few seconds of car current changes nothing
    // ===================================================================================================================

    [TestMethod]
    public async Task AFourSecondBlipOf7A_ChangesNothing_AndASteadyDrawStopsTheBattery()
    {
        Rig rig = new(HalfPastOne, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        await rig.PassAtAsync(HalfPastOne);
        rig.Sent.ShouldBeEmpty();

        // 4 s of 7 A, as Super Eco started the car on 2026-12-04, then it drops again.
        rig.CarAmps = 7;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(1));
        await rig.PassAtAsync(HalfPastOne.AddSeconds(4));
        rig.CarAmps = 0;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(5));
        await rig.PassAtAsync(HalfPastOne.AddSeconds(40));
        rig.Sent.ShouldBeEmpty();

        // A draw that stays: stopped once it has lasted 10 s, not before.
        rig.CarAmps = 7;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(60));
        await rig.PassAtAsync(HalfPastOne.AddSeconds(68));
        rig.Sent.ShouldBeEmpty();
        await rig.PassAtAsync(HalfPastOne.AddSeconds(71));
        rig.Sent.ShouldBe([BatteryState.Stopped]);
    }

    [TestMethod]
    public async Task ADipInACharge_IsBridged_AndTheCarStopsCountingOnlyAfter30Seconds()
    {
        Rig rig = new(HalfPastOne, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        rig.CarAmps = 7;
        await rig.PassAtAsync(HalfPastOne);
        rig.Current.ShouldBe(BatteryState.Stopped);
        rig.Sent.Count.ShouldBe(1);

        rig.CarAmps = 0;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(5));
        rig.CarAmps = 7;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(15));
        rig.CarAmps = 0;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(20));
        await rig.PassAtAsync(HalfPastOne.AddSeconds(45));
        rig.Sent.Count.ShouldBe(1);

        await rig.PassAtAsync(HalfPastOne.AddSeconds(51));
        rig.Sent.ShouldBe([BatteryState.Stopped, BatteryState.NormalTOU]);
    }

    [TestMethod]
    public async Task ThePassIsScheduled_ForTheMomentTheDampedAnswerChanges()
    {
        // A steady current sends no further change, so nothing would wake the controller at the 10 s mark.
        Rig rig = new(HalfPastOne, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        await rig.PassAtAsync(HalfPastOne);
        rig.Scheduler.ClearReceivedCalls();

        rig.CarAmps = 7;
        await rig.PassAtAsync(HalfPastOne.AddSeconds(2));

        rig.Scheduler.ReceivedCalls().ShouldNotBeEmpty();
    }

    [TestMethod]
    public void TheDamper_TakesTheFirstReadingAsItIs_AndNeedsAChangeToLast()
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(HalfPastOne);
        CarChargeDamper damper = new(time);

        damper.Observe(7).ShouldBeTrue();
        damper.ChangesIn.ShouldBeNull();

        time.SetSpecificDateTime(HalfPastOne.AddSeconds(1));
        damper.Observe(0).ShouldBeTrue();
        damper.ChangesIn.ShouldBe(TimeSpan.FromSeconds(30));
        time.SetSpecificDateTime(HalfPastOne.AddSeconds(31));
        damper.Observe(0).ShouldBeFalse();
        damper.Observe(null).ShouldBeFalse();
        damper.Observe(1.0).ShouldBeFalse();
        damper.Observe(1.1).ShouldBeFalse();
        damper.ChangesIn.ShouldBe(TimeSpan.FromSeconds(10));
    }

    // ===================================================================================================================
    // Fix 5: Octopus changing its planned dispatches re-plans and republishes at once
    // ===================================================================================================================

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        return condition();
    }

    [TestMethod]
    public async Task APlannedDispatchesChange_RemakesThePlanAndTheProjectionAtOnce()
    {
        Rig rig = new(HalfPastOne, realPlans: false);
        rig.PlanSays(AutoAction.SelfUse);
        rig.Sut.Start();

        await rig.PassAtAsync(HalfPastOne);
        rig.Plans.ClearReceivedCalls();

        // 14:19:28 on 2026-12-04: Home Assistant cleared the dispatches half a second after the plan that priced them was published.
        rig.Car.PlannedDispatchesChanged += Raise.Event<Func<Task>>();

        (await WaitFor(() => rig.Plans.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAutoPlanService.GetProjectionAsync) && c.GetArguments()[1] is true))).ShouldBeTrue();
        await rig.Plans.Received().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);

        // And only that once: the next ordinary pass re-makes nothing.
        rig.Plans.ClearReceivedCalls();
        await rig.PassAtAsync(HalfPastOne.AddSeconds(10));
        await rig.Plans.DidNotReceive().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
        await rig.Plans.DidNotReceive().GetProjectionAsync(Arg.Any<AutoPlanRequest>(), true);
    }

    [TestMethod]
    public void TheFingerprintOfPlannedDispatches_IgnoresOrderAndFormatting_ButNotAMovedWindow()
    {
        (DateTimeOffset, DateTimeOffset) a = (At(14, 30), At(15, 0));
        (DateTimeOffset, DateTimeOffset) b = (At(15, 30), At(18, 0));

        OctopusDispatches.Key([a, b]).ShouldBe(OctopusDispatches.Key([b, a]));
        OctopusDispatches.Key([(a.Item1.ToOffset(TimeSpan.FromHours(1)), a.Item2.ToOffset(TimeSpan.FromHours(1))), b]).ShouldBe(OctopusDispatches.Key([a, b]));
        OctopusDispatches.Key([a, b]).ShouldNotBe(OctopusDispatches.Key([a, (At(15, 0), At(17, 30))]));
        OctopusDispatches.Key([a, b]).ShouldNotBe(OctopusDispatches.Key([a]));
        OctopusDispatches.Key([]).ShouldBe(string.Empty);
    }

    [TestMethod]
    public void OnlyTheDispatchingSensors_AreWatched_AndOnlyTheirPlannedWindowsCount()
    {
        OctopusDispatches.IsDispatchingSensor("binary_sensor.octopus_energy_a_1234_intelligent_dispatching").ShouldBeTrue();
        OctopusDispatches.IsDispatchingSensor("sensor.octopus_energy_a_1234_intelligent_dispatching").ShouldBeFalse();
        OctopusDispatches.IsDispatchingSensor("binary_sensor.octopus_energy_a_1234_something_else").ShouldBeFalse();

        EntityState withBoth = new()
        {
            State = "off",
            AttributesJson = JsonDocument.Parse("""
                { "planned_dispatches": [ { "start": "2026-12-04T15:30:00+00:00", "end": "2026-12-04T18:00:00+00:00" } ],
                  "completed_dispatches": [ { "start": "2026-12-04T12:00:00+00:00", "end": "2026-12-04T12:30:00+00:00" } ] }
                """).RootElement,
        };
        OctopusDispatches.PlannedIn(withBoth).ShouldHaveSingleItem().Start.ShouldBe(At(15, 30));
        OctopusDispatches.PlannedIn(new EntityState { State = "unavailable" }).ShouldBeEmpty();
        OctopusDispatches.PlannedIn(null).ShouldBeEmpty();
    }
}
