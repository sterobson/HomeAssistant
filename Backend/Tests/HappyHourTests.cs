using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// Octoplus weekend Happy Hours (owner, 2026-12-08): booking them and planning around them. Everything here is faked: no test
/// calls Home Assistant or books anything.
/// </summary>
internal static class HappyHourFixtures
{
    public const string EventsEntity = "event.octopus_energy_a_00000000_octoplus_power_up_events";
    public const string HoursSensor = "sensor.octopus_energy_a_00000000_octoplus_weekend_happy_hours";

    /// <summary>Thursday 10 December 2026, when a weekend's slots are announced.</summary>
    public static readonly DateTimeOffset Thursday = PowerDownFixtures.Utc(12, 10, 12);

    public static DateTimeOffset Sunday(int hour) => PowerDownFixtures.Utc(12, 13, hour);
}

[TestClass]
public sealed class HappyHourBookingTests
{
    private sealed class Rig
    {
        public IHaContext Ha { get; } = Substitute.For<IHaContext, IConfirmedServiceCaller>();
        public FakeDeviceSettingsPersistenceService Settings { get; } = new();
        public PowerDownFixtures.LondonTime Time { get; } = new() { Now = HappyHourFixtures.Thursday };
        public IVppEventSource Vpp { get; } = Substitute.For<IVppEventSource>();
        public IPowerDownSessions PowerDowns { get; } = Substitute.For<IPowerDownSessions>();
        public IAutoPlanService Plans { get; } = Substitute.For<IAutoPlanService>();
        public ICarCharger Car { get; } = Substitute.For<ICarCharger>();
        public HappyHourBookings Bookings { get; private set; } = new();
        public List<(string Service, string? Entity, string Code)> Calls { get; } = [];
        public Func<bool> Answer { get; set; } = () => true;
        public HappyHourService Sut { get; private set; }
        public IGracefulShutdownService Shutdown { get; } = Substitute.For<IGracefulShutdownService>();

        private readonly Dictionary<string, EntityState> _states = [];
        private readonly string? _path;

        public Rig(string? path = null)
        {
            _path = path;
            Ha.GetAllEntities().Returns(_ => _states.Keys.Select(id => new Entity(Ha, id)).ToList());
            Ha.GetState(Arg.Any<string>()).Returns(call => _states.GetValueOrDefault(call.Arg<string>()));
            ((IConfirmedServiceCaller)Ha).CallServiceConfirmedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ServiceTarget?>(), Arg.Any<object?>())
                .Returns(call =>
                {
                    ((string)call[0]).ShouldBe("octopus_energy");
                    string code = JsonSerializer.SerializeToElement(call[3]).GetProperty("event_code").GetString()!;
                    Calls.Add(((string)call[1], ((ServiceTarget?)call[2])?.EntityIds?.Single(), code));
                    return Task.FromResult(Answer());
                });
            Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns(new List<VppEvent>());
            PowerDowns.Sessions.Returns(new List<PowerDownSession>());
            Car.IsPluggedIn.Returns(false);
            Sut = Make();
        }

        public HappyHourService Make()
        {
            Bookings = new HappyHourBookings();
            return Sut = new HappyHourService(Ha, Settings, Vpp, PowerDowns, Plans, Car, Bookings, Time, Substitute.For<IScheduler>(),
                Shutdown, Substitute.For<ILogger<HappyHourService>>(), _path);
        }

        public static object Offered(int id, DateTimeOffset start, string availability = "AVAILABLE") => new
        {
            id,
            code = $"HH_{id}",
            start = start.ToString("O"),
            end = start.AddHours(1).ToString("O"),
            duration_in_minutes = 60,
            availability,
        };

        /// <summary>The account's own joined event: no code.</summary>
        public static object Listed(int id, DateTimeOffset start) => new
        {
            id,
            code = (string?)null,
            start = start.ToString("O"),
            end = start.AddHours(1).ToString("O"),
            duration_in_minutes = 60,
        };

        /// <summary>A past free electricity session, which is always in the list and has a code.</summary>
        private static readonly object Old = new
        {
            id = 1,
            code = "13",
            start = "2026-03-01T12:00:00+00:00",
            end = "2026-03-01T13:00:00+00:00",
            duration_in_minutes = 60,
        };

        public void Entity(object[]? available = null, object[]? listed = null, string hours = "2")
        {
            string json = JsonSerializer.Serialize(new { available_events = available ?? [], events = new[] { Old }.Concat(listed ?? []) });
            _states[HappyHourFixtures.EventsEntity] = new EntityState
            {
                EntityId = HappyHourFixtures.EventsEntity,
                State = "unknown",
                AttributesJson = JsonDocument.Parse(json).RootElement,
            };
            _states[HappyHourFixtures.HoursSensor] = new EntityState { EntityId = HappyHourFixtures.HoursSensor, State = hours };
        }

        public Task CheckAsync(TimeSpan after)
        {
            Time.Now += after;
            return Sut.CheckAsync();
        }
    }

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    [TestMethod]
    public async Task ASlotIsBooked_AndPlannedAsFreeOnlyOnceOctopusListsIt()
    {
        Rig rig = new();
        rig.Entity([Rig.Offered(52, HappyHourFixtures.Sunday(12)), Rig.Offered(51, HappyHourFixtures.Sunday(11))], hours: "1");

        await rig.Sut.CheckAsync();

        rig.Calls.ShouldBe([("join_octoplus_weekend_happy_hour_event", HappyHourFixtures.EventsEntity, "HH_51")]);
        rig.Bookings.Booked.ShouldBeEmpty("accepted is not booked");

        rig.Entity([Rig.Offered(52, HappyHourFixtures.Sunday(12))], [Rig.Listed(51, HappyHourFixtures.Sunday(11))], hours: "0");
        await rig.CheckAsync(Minute);

        rig.Bookings.Booked.ShouldBe([new HappyHourWindow(HappyHourFixtures.Sunday(11), HappyHourFixtures.Sunday(12))]);
        rig.Calls.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task AJoinedEventTheAppDidNotAskFor_IsAPowerUp_AndABookedHourIsNot()
    {
        Rig rig = new();
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11))], hours: "1");
        await rig.CheckAsync(Minute);

        rig.Entity(listed: [Rig.Listed(51, HappyHourFixtures.Sunday(11)), Rig.Listed(900, HappyHourFixtures.Sunday(15))], hours: "0");
        await rig.CheckAsync(Minute);

        rig.Bookings.Booked.ShouldBe([new HappyHourWindow(HappyHourFixtures.Sunday(11), HappyHourFixtures.Sunday(12))]);
        rig.Bookings.PowerUps.ShouldBe([new PowerUpWindow(HappyHourFixtures.Sunday(15), HappyHourFixtures.Sunday(16))]);
        rig.Calls.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task AJoinedEventUnderAnotherId_AtTheSameTimes_CountsAsListed()
    {
        Rig rig = new();
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11))]);
        await rig.Sut.CheckAsync();

        rig.Entity(listed: [Rig.Listed(900, HappyHourFixtures.Sunday(11))]);
        await rig.CheckAsync(Minute);

        rig.Bookings.Booked.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task TheSlotWithTheMostRoomInTheBattery_IsPreferredToTheEarliest()
    {
        Rig rig = new();
        rig.Settings.Settings.Battery = new BatterySettingsDto { BatteryCapacityKwh = 20 };
        PlannedSlot At(int hour, double soc) => new(HappyHourFixtures.Sunday(hour), 1, AutoAction.SelfUse, soc, soc, 0, 0, 0, 0, 0, 0, "");
        rig.Plans.LatestProjection.Returns(new AutoProjection([], new AutoPlan([At(11, 19), At(12, 18), At(13, 12)], 0), HappyHourFixtures.Thursday));
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11)), Rig.Offered(52, HappyHourFixtures.Sunday(12)), Rig.Offered(53, HappyHourFixtures.Sunday(13))]);

        await rig.Sut.CheckAsync();

        rig.Calls.Single().Code.ShouldBe("HH_53");
    }

    [TestMethod]
    public async Task AnExpectedCarCharge_AddsToWhatASlotIsWorth()
    {
        Rig rig = new();
        rig.Settings.Settings.CarCharger = new CarChargerSettingsDto
        {
            ExpectedCharging = [new ExpectedCarChargeDto { Days = HomeAssistant.Shared.Climate.Days.Sunday, Start = "13:00", End = "14:00" }],
        };
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11)), Rig.Offered(53, HappyHourFixtures.Sunday(13))]);

        await rig.Sut.CheckAsync();

        rig.Calls.Single().Code.ShouldBe("HH_53");
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("unknown")]
    [DataRow("unavailable")]
    public async Task NothingIsBooked_WithoutHoursToSpend(string hours)
    {
        Rig rig = new();
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11))], hours: hours);

        await rig.Sut.CheckAsync();

        rig.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task SwitchingTheSettingOff_StopsBooking_ButNotTheUseOfAnHourAlreadyBooked()
    {
        Rig rig = new();
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11))]);
        await rig.Sut.CheckAsync();

        rig.Settings.Settings.Battery = new BatterySettingsDto { HappyHourBooking = false };
        rig.Entity([Rig.Offered(60, HappyHourFixtures.Sunday(14))], [Rig.Listed(51, HappyHourFixtures.Sunday(11))]);
        await rig.CheckAsync(TimeSpan.FromHours(1));

        rig.Calls.Count.ShouldBe(1);
        rig.Bookings.Booked.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task FullSlots_VppExportEvents_AndJoinedPowerDowns_AreSkipped()
    {
        Rig rig = new();
        rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>())
            .Returns(new List<VppEvent> { new(HappyHourFixtures.Sunday(12), HappyHourFixtures.Sunday(13), VppEventDirection.Export, false) });
        rig.PowerDowns.Sessions.Returns(new List<PowerDownSession> { PowerDownFixtures.Session(HappyHourFixtures.Sunday(13), joined: true) });
        rig.Entity([
            Rig.Offered(51, HappyHourFixtures.Sunday(11), "Full"), Rig.Offered(52, HappyHourFixtures.Sunday(12)),
            Rig.Offered(53, HappyHourFixtures.Sunday(13)), Rig.Offered(54, HappyHourFixtures.Sunday(14))]);

        await rig.Sut.CheckAsync();

        rig.Calls.Single().Code.ShouldBe("HH_54");
    }

    [TestMethod]
    public async Task NoMoreThanTwoAWeekend_HoweverManyHoursThereAre()
    {
        Rig rig = new();
        DateTimeOffset nextSunday = HappyHourFixtures.Sunday(11).AddDays(7);
        object[] offered = [
            Rig.Offered(51, HappyHourFixtures.Sunday(11)), Rig.Offered(52, HappyHourFixtures.Sunday(12)),
            Rig.Offered(53, HappyHourFixtures.Sunday(13)), Rig.Offered(61, nextSunday)];

        rig.Entity(offered, hours: "5");
        await rig.Sut.CheckAsync();
        rig.Entity(offered[1..], [Rig.Listed(51, HappyHourFixtures.Sunday(11))], "4");
        await rig.CheckAsync(Minute);
        rig.Entity(offered[2..], [Rig.Listed(51, HappyHourFixtures.Sunday(11)), Rig.Listed(52, HappyHourFixtures.Sunday(12))], "3");
        await rig.CheckAsync(Minute);

        rig.Calls.Select(c => c.Code).ShouldBe(["HH_51", "HH_52", "HH_61"]);
    }

    [TestMethod]
    public async Task AnHourBookedByHand_CountsTowardsTheWeekend_AndIsNotPlannedAsFree()
    {
        Rig rig = new();
        rig.Entity([Rig.Offered(53, HappyHourFixtures.Sunday(13))],
            [Rig.Listed(51, HappyHourFixtures.Sunday(11)), Rig.Listed(52, HappyHourFixtures.Sunday(12))]);

        await rig.Sut.CheckAsync();

        rig.Calls.ShouldBeEmpty();
        rig.Bookings.Booked.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnAcceptedBookingNeverListed_IsNotSentAgain_AndStillCountsAsSpent()
    {
        Rig rig = new();
        object[] offered = [Rig.Offered(51, HappyHourFixtures.Sunday(11)), Rig.Offered(52, HappyHourFixtures.Sunday(12))];
        rig.Entity(offered, hours: "1");

        await rig.Sut.CheckAsync();
        await rig.CheckAsync(TimeSpan.FromMinutes(21));
        await rig.CheckAsync(TimeSpan.FromHours(3));

        rig.Calls.Count.ShouldBe(1);
        rig.Bookings.Booked.ShouldBeEmpty();
        rig.Sut.Records.Single().WarnedUnlisted.ShouldBeTrue();
    }

    [TestMethod]
    public async Task ARefusedBooking_IsTriedThreeTimesAndNoMore()
    {
        Rig rig = new() { Answer = () => false };
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11))]);

        await rig.Sut.CheckAsync();
        await rig.CheckAsync(TimeSpan.FromMinutes(10));
        rig.Calls.Count.ShouldBe(1, "half an hour between tries at one slot");

        for (int i = 0; i < 5; i++)
        {
            await rig.CheckAsync(TimeSpan.FromMinutes(31));
        }

        rig.Calls.Count.ShouldBe(3);
        rig.Bookings.Booked.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AfterARefusal_AnotherSlotIsTried_AFewMinutesLater()
    {
        Rig rig = new() { Answer = () => false };
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11)), Rig.Offered(52, HappyHourFixtures.Sunday(12))]);

        await rig.Sut.CheckAsync();
        await rig.CheckAsync(Minute);
        rig.Calls.Count.ShouldBe(1);
        await rig.CheckAsync(TimeSpan.FromMinutes(5));

        rig.Calls.Select(c => c.Code).ShouldBe(["HH_51", "HH_52"]);
    }

    [TestMethod]
    public async Task TheAttemptIsOnDiskBeforeItIsSent_AndARestartDoesNotSendItAgain()
    {
        string path = Path.Combine(Path.GetTempPath(), $"happy-{Guid.NewGuid():N}.json");
        try
        {
            Rig rig = new(path);
            string? savedWhenSent = null;
            rig.Answer = () =>
            {
                savedWhenSent = File.ReadAllText(path);
                throw new InvalidOperationException("the app stops part-way");
            };
            rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11))]);

            await rig.Sut.CheckAsync();
            savedWhenSent.ShouldNotBeNull().ShouldContain("HH_51");

            rig.Make();
            rig.Answer = () => true;
            await rig.CheckAsync(TimeSpan.FromHours(2));
            rig.Calls.Count.ShouldBe(1);

            // Listed later: it did go through, and it is the app's.
            rig.Entity(listed: [Rig.Listed(51, HappyHourFixtures.Sunday(11))], hours: "0");
            await rig.CheckAsync(Minute);
            rig.Make();
            rig.Bookings.Booked.Count.ShouldBe(1, "known from the file as soon as the app starts");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task AnInstanceTheAppHasFinishedWith_BooksNothing()
    {
        Rig rig = new();
        rig.Shutdown.ShutdownToken.Returns(new System.Threading.CancellationToken(true));
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11))]);

        await rig.Sut.CheckAsync();

        rig.Calls.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnHourNoLongerListed_IsNoLongerPlannedAsFree()
    {
        Rig rig = new();
        rig.Entity([Rig.Offered(51, HappyHourFixtures.Sunday(11))]);
        await rig.Sut.CheckAsync();
        rig.Entity(listed: [Rig.Listed(51, HappyHourFixtures.Sunday(11))], hours: "0");
        await rig.CheckAsync(Minute);

        rig.Entity(hours: "1");
        await rig.CheckAsync(Minute);

        rig.Bookings.Booked.ShouldBeEmpty();
        rig.Calls.Count.ShouldBe(1);
    }
}

[TestClass]
public sealed class HappyHourPlanTests
{
    private static readonly DateTimeOffset SaturdayEvening = PowerDownFixtures.Utc(12, 12, 22);
    private static readonly DateTimeOffset Eleven = HappyHourFixtures.Sunday(11);
    private static readonly HappyHourWindow Booked = new(Eleven, Eleven.AddHours(1));
    private static readonly AutoBattery Battery = new(20.4, 3, 5, 8, 3.68);

    private static bool Night(DateTimeOffset at) => at.TimeOfDay >= new TimeSpan(23, 30, 0) || at.TimeOfDay < new TimeSpan(5, 30, 0);

    /// <summary>Saturday 22:00 to Monday 06:00: a night rate, a day rate, no export price, 0.4 kW of use.</summary>
    private static List<AutoSlot> Weekend(HappyHourWindow? booked) =>
        Enumerable.Range(0, 64)
            .Select(i => SaturdayEvening.AddMinutes(30 * i))
            .Select(start => new AutoSlot(start, 0.5, Night(start) ? 7.6 : 35.6, 0, 0, 0.2, false, false, new SlotRule.Free(),
                FreeImportKwh: booked == null ? 0 : HappyHours.FreeImportKwh([booked], start, start.AddMinutes(30), [], false)))
            .ToList();

    private static AutoPlan Plan(List<AutoSlot> slots, double soc = 5) => AutoPlanner.Plan(slots, Battery, soc, displayZone: PowerDownFixtures.London);

    private static double Bought(AutoPlan plan, DateTimeOffset from, DateTimeOffset to) =>
        plan.Slots.Where(s => s.Start >= from && s.Start < to).Sum(s => s.ImportKwh);

    [TestMethod]
    public void TheBatteryFillsInTheFreeHour_AndLessIsBoughtTheNightBefore()
    {
        AutoPlan without = Plan(Weekend(null));
        AutoPlan with = Plan(Weekend(Booked));

        List<PlannedSlot> hour = [.. with.Slots.Where(s => s.Start >= Eleven && s.Start < Eleven.AddHours(1))];
        hour.Count.ShouldBe(2);
        hour.ShouldAllBe(s => s.Action == AutoAction.Charge);
        hour.ShouldAllBe(s => s.CostPence == 0);
        hour.ShouldAllBe(s => s.ExportKwh == 0);
        hour[0].Reason.ShouldBe("Happy Hour: charging while grid power is free");
        (hour[^1].SocEndKwh - hour[0].SocStartKwh).ShouldBeGreaterThan(4.5);

        Bought(with, SaturdayEvening, Eleven).ShouldBeLessThan(Bought(without, SaturdayEvening, Eleven) - 2);

        // The free hour is not taken for the cheapest price going: the following night is still bought.
        DateTimeOffset sundayNight = PowerDownFixtures.Utc(12, 13, 23, 30);
        Bought(with, sundayNight, sundayNight.AddHours(6)).ShouldBeGreaterThan(2);
    }

    [TestMethod]
    public void AFullBattery_WaitsThroughTheFreeHour_RatherThanFeedingTheHouse()
    {
        List<AutoSlot> slots = Enumerable.Range(0, 8)
            .Select(i => new AutoSlot(Eleven.AddMinutes(30 * i), 0.5, 35.6, 12, 0, 0.5, false, false, new SlotRule.Free(), FreeImportKwh: i < 2 ? 8 : 0))
            .ToList();

        AutoPlan plan = Plan(slots, 20.4);

        plan.Slots.Take(2).ShouldAllBe(s => s.Action == AutoAction.Hold && s.CostPence == 0);
        plan.Slots[0].Reason.ShouldBe("Happy Hour: grid power is free, so the battery waits");
    }

    [TestMethod]
    public void ImportPastTheAllowance_IsPaidFor()
    {
        List<AutoSlot> slots = [new AutoSlot(Eleven, 0.5, 35.6, 12, 0, 10, false, false, new SlotRule.Free(), FreeImportKwh: 8)];

        PlannedSlot slot = AutoPlanner.Plan(slots, Battery with { LoadMargin = 1 }, 20.4, displayZone: PowerDownFixtures.London).Slots.Single();

        slot.CostPence.ShouldBe(2 * 35.6, 1e-6);
    }

    [TestMethod]
    public void ASlotARuleFixes_IsLeftAsTheRuleSays()
    {
        List<AutoSlot> slots = [new AutoSlot(Eleven, 0.5, 35.6, 12, 0, 0.5, false, false, new SlotRule.SelfUseOnly(), FreeImportKwh: 8)];

        PlannedSlot slot = Plan(slots, 10).Slots.Single();

        slot.Action.ShouldBe(AutoAction.SelfUse);
        slot.Reason.ShouldNotStartWith("Happy Hour");
    }

    private static List<AutoSlot> Built(IReadOnlyList<HappyHourWindow>? booked, PowerDownPlan? powerDowns = null, params VppEvent[] events)
    {
        AutoPlanRequest request = new(SaturdayEvening, 30, AutoAction.SelfUse, 15,
            [new PricePoint(PowerDownFixtures.Utc(12, 12, 0), 35.6, 12)], events, _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);
        Dictionary<DateOnly, double?[]> noPast = [];
        Dictionary<DateTime, double> noHours = [];
        return AutoPlanService.BuildSlotsWithCar(request, PowerDownFixtures.London, 2, noPast, noPast, noHours, noHours, [], null,
            powerDowns: powerDowns, happyHours: booked).Slots;
    }

    [TestMethod]
    public void OnlyTheSlotsInsideABookedHour_AreFree_AndWithNoneThePlanIsAsItWas()
    {
        List<AutoSlot> slots = Built([Booked]);

        slots.Where(s => s.FreeImportKwh > 0).Select(s => (s.Start, s.FreeImportKwh)).ShouldBe([(Eleven, 8d), (Eleven.AddMinutes(30), 8d)]);
        Built([]).ShouldBe(Built(null));
        Built(null).ShouldAllBe(s => s.FreeImportKwh == 0);
    }

    [TestMethod]
    public void AVppExportEvent_ComesFirst_ThenAPowerDown()
    {
        VppEvent vpp = new(Eleven, Eleven.AddMinutes(30), VppEventDirection.Export, false);
        List<AutoSlot> withEvent = Built([Booked], events: vpp);
        withEvent.Single(s => s.Start == Eleven).FreeImportKwh.ShouldBe(0);
        withEvent.Single(s => s.Start == Eleven).IsVppExport.ShouldBeTrue();
        withEvent.Single(s => s.Start == Eleven.AddMinutes(30)).FreeImportKwh.ShouldBe(8);

        PowerDownPlan session = new([PowerDownFixtures.Session(Eleven, joined: true)], 0);
        Built([Booked], session).ShouldAllBe(s => s.FreeImportKwh == 0);
    }
}

/// <summary>From a booking to the inverter: the real planner and controller, with a faked battery and nothing booked.</summary>
[TestClass]
public sealed class HappyHourControlTests
{
    private static readonly DateTimeOffset Nine = PowerDownFixtures.Utc(12, 6, 9);
    private static readonly DateTimeOffset Eleven = PowerDownFixtures.Utc(12, 6, 11);

    private static HappyHourBookings Booked()
    {
        HappyHourBookings bookings = new();
        bookings.Set([new HappyHourWindow(Eleven, Eleven.AddHours(1))]);
        return bookings;
    }

    [TestMethod]
    public async Task InABookedHour_TheControllerChargesTheBattery_AndSaysWhy()
    {
        CarLoopControlTests.Rig rig = new(Nine, realPlans: true, happyHours: Booked()) { Soc = 40 };

        await rig.PassAtAsync(Eleven.AddMinutes(5));

        rig.Current.ShouldBe(BatteryState.ForceCharging);
        await WaitFor(() => rig.Posted.ToArray().Any(d => d.Reason.Contains("Happy Hour: charging while grid power is free")));
    }

    [TestMethod]
    public async Task WithNothingBooked_TheSameTimeBuysNothing()
    {
        CarLoopControlTests.Rig rig = new(Nine, realPlans: true, happyHours: new HappyHourBookings()) { Soc = 40 };

        await rig.PassAtAsync(Eleven.AddMinutes(5));

        rig.Sent.ShouldNotContain(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task ANewBooking_ReMakesThePlan_AndWakesTheControllerAtItsStart()
    {
        HappyHourBookings bookings = new();
        CarLoopControlTests.Rig rig = new(Nine, realPlans: false, happyHours: bookings);
        rig.Sut.Start();
        rig.PlanSays(AutoAction.SelfUse);
        await rig.PassAtAsync(Nine);
        rig.Plans.ClearReceivedCalls();
        rig.Scheduler.ClearReceivedCalls();

        bookings.Set([new HappyHourWindow(Eleven, Eleven.AddHours(1))]);

        TimeSpan untilStart = Eleven - Nine + TimeSpan.FromSeconds(1);
        await WaitFor(() => rig.Scheduler.ReceivedCalls().Any(c => c.GetArguments().OfType<TimeSpan>().Contains(untilStart)));
        await rig.Plans.Received().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        condition().ShouldBeTrue();
    }
}
