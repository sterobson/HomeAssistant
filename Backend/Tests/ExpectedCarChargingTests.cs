using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Climate;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// The owner's expected car charging (2026-12-02): windows on the house's local clock laid out in real time, put into the
/// 7-day projection's slots and never into the plan the controller follows.
/// </summary>
[TestClass]
public sealed class ExpectedCarChargingTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private static ExpectedCarChargeDto Window(Days days, string start, string end, double? kw = null, double? kwh = null) =>
        new() { Id = Guid.NewGuid().ToString(), Days = days, Start = start, End = end, Kw = kw, Kwh = kwh };

    private static List<PricePoint> IogPrices(DateTimeOffset from, int days)
    {
        List<PricePoint> prices = [];
        for (int d = 0; d < days; d++)
        {
            DateTimeOffset day = new DateTimeOffset(from.Year, from.Month, from.Day, 0, 0, 0, TimeSpan.Zero).AddDays(d);
            prices.Add(new PricePoint(day, 7.6, 12));
            prices.Add(new PricePoint(day.AddHours(5.5), 35.6, 12));
            prices.Add(new PricePoint(day.AddHours(23.5), 7.6, 12));
        }

        return prices;
    }

    private static AutoPlanRequest Request(DateTimeOffset now, bool carNow = false) =>
        new(now, 50, AutoAction.SelfUse, 20, IogPrices(now, 2), [], _ => new SlotRule.Free(), carNow, 20.4, 3680, 5, 8);

    // ----- Laying windows out on the local clock -----

    [TestMethod]
    public void AWindow_BecomesASessionOnEachDayItAppliesTo()
    {
        ExpectedCarChargeDto window = Window(Days.Monday | Days.Wednesday, "23:30", "03:30");

        List<ExpectedCarCharging.Session> sessions = ExpectedCarCharging.Expand([window], TimeZoneInfo.Utc, Noon, Noon.AddDays(8));

        // 2 December 2026 is a Wednesday: it, then Monday the 7th, then Wednesday the 9th (23:30 + 4 h runs into the 10th).
        sessions.Select(s => s.Start).ShouldBe([
            new DateTimeOffset(2026, 12, 2, 23, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 7, 23, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 9, 23, 30, 0, TimeSpan.Zero),
        ]);
        sessions[0].End.ShouldBe(new DateTimeOffset(2026, 12, 3, 3, 30, 0, TimeSpan.Zero));
        sessions[0].Kw.ShouldBe(ExpectedCarCharging.DefaultKw);
    }

    [TestMethod]
    public void AWindowPastMidnight_BelongsToTheDayItStartedOn_AndStillCountsAfterMidnight()
    {
        ExpectedCarChargeDto window = Window(Days.Monday, "23:00", "02:00");
        DateTimeOffset tuesdayHalfPastMidnight = new(2026, 12, 8, 0, 30, 0, TimeSpan.Zero);

        List<ExpectedCarCharging.Session> sessions = ExpectedCarCharging.Expand([window], TimeZoneInfo.Utc, tuesdayHalfPastMidnight, tuesdayHalfPastMidnight.AddHours(6));

        sessions.Count.ShouldBe(1);
        sessions[0].Start.ShouldBe(new DateTimeOffset(2026, 12, 7, 23, 0, 0, TimeSpan.Zero));
        sessions[0].KwhBetween(tuesdayHalfPastMidnight, tuesdayHalfPastMidnight.AddHours(6)).ShouldBe(7.0 * 1.5, 1e-9);
    }

    [TestMethod]
    public void TheLocalTimeStaysTheSame_InSummerTime()
    {
        DateTimeOffset now = new(2027, 7, 1, 12, 0, 0, TimeSpan.Zero);

        List<ExpectedCarCharging.Session> sessions = ExpectedCarCharging.Expand([Window(Days.Everyday, "23:30", "03:30")], London, now, now.AddDays(1));

        // 23:30 in British Summer Time is 22:30 UTC.
        sessions[0].Start.ShouldBe(new DateTimeOffset(2027, 7, 1, 22, 30, 0, TimeSpan.Zero));
    }

    [TestMethod]
    public void AWindowAcrossTheClocksGoingForward_KeepsItsLocalEndTime_SoIsAnHourShorter()
    {
        // 28 March 2027: at 01:00 GMT the clocks go to 02:00. A window from 00:30 to 04:30 ends at 04:30 BST, which is 03:30 UTC: three real hours.
        DateTimeOffset now = new(2027, 3, 27, 12, 0, 0, TimeSpan.Zero);

        List<ExpectedCarCharging.Session> sessions = ExpectedCarCharging.Expand([Window(Days.Sunday, "00:30", "04:30")], London, now, now.AddDays(3));

        sessions.Count.ShouldBe(1);
        sessions[0].Start.ShouldBe(new DateTimeOffset(2027, 3, 28, 0, 30, 0, TimeSpan.Zero));
        sessions[0].End.ShouldBe(new DateTimeOffset(2027, 3, 28, 3, 30, 0, TimeSpan.Zero));
    }

    [TestMethod]
    public void AStartInTheHourThatDoesNotExist_BeginsWhenTheHourEnds()
    {
        // 01:30 on 28 March 2027 never happens in London; 02:00 BST is 01:00 UTC, so the window starts at 02:30 BST = 01:30 UTC.
        DateTimeOffset now = new(2027, 3, 27, 12, 0, 0, TimeSpan.Zero);

        List<ExpectedCarCharging.Session> sessions = ExpectedCarCharging.Expand([Window(Days.Sunday, "01:30", "02:30")], London, now, now.AddDays(3));

        sessions[0].Start.ShouldBe(new DateTimeOffset(2027, 3, 28, 1, 30, 0, TimeSpan.Zero));
    }

    [TestMethod]
    public void AStartInTheHourThatHappensTwice_IsTakenTheFirstTime()
    {
        // 31 October 2027: at 02:00 BST the clocks go back to 01:00 GMT, so 01:30 happens at 00:30 UTC and again at 01:30 UTC.
        DateTimeOffset now = new(2027, 10, 30, 12, 0, 0, TimeSpan.Zero);

        List<ExpectedCarCharging.Session> sessions = ExpectedCarCharging.Expand([Window(Days.Sunday, "01:30", "02:30")], London, now, now.AddDays(3));

        sessions[0].Start.ShouldBe(new DateTimeOffset(2027, 10, 31, 0, 30, 0, TimeSpan.Zero));
    }

    [TestMethod]
    public void AnEnergyCap_StopsTheChargeOnceItIsDelivered()
    {
        // 7 kW for a four-hour window, but only 10 kWh wanted: it charges for 10 / 7 hours from the start, then stops.
        ExpectedCarChargeDto window = Window(Days.Everyday, "23:30", "03:30", kw: 7, kwh: 10);
        DateTimeOffset from = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

        ExpectedCarCharging.Session session = ExpectedCarCharging.Expand([window], TimeZoneInfo.Utc, from, from.AddDays(1))[0];

        session.ChargingEnd.ShouldBe(session.Start.AddHours(10.0 / 7));
        session.KwhBetween(session.Start, session.End).ShouldBe(10, 1e-9);
        session.KwhBetween(session.Start, session.Start.AddMinutes(30)).ShouldBe(3.5, 1e-9);
        session.KwhBetween(session.Start.AddHours(2), session.End).ShouldBe(0);
    }

    [TestMethod]
    public void AnUnreadableWindow_IsSkipped_AndNoWindowsMeansNoSessions()
    {
        List<ExpectedCarChargeDto> windows =
        [
            Window(Days.Everyday, "25:00", "02:00"),
            Window(Days.Everyday, "23:30", "23:30"),
            Window(Days.Unspecified, "23:30", "01:30"),
            Window(Days.Everyday, "22:00", "23:00"),
        ];

        ExpectedCarCharging.Expand(windows, TimeZoneInfo.Utc, Noon, Noon.AddDays(1)).Count.ShouldBe(1);
        ExpectedCarCharging.Expand(null, TimeZoneInfo.Utc, Noon, Noon.AddDays(1)).ShouldBeEmpty();
        ExpectedCarCharging.Expand([], TimeZoneInfo.Utc, Noon, Noon.AddDays(1)).ShouldBeEmpty();
    }

    // ----- In the slots -----

    [TestMethod]
    public void TheCar_IsAddedToTheUseOfEachSlotInTheWindow_AndNowhereElse()
    {
        ExpectedCarChargeDto window = Window(Days.Everyday, "23:30", "03:30", kw: 7);
        AutoPlanRequest request = Request(Noon);

        (List<AutoSlot> without, List<double> noCar) = AutoPlanService.BuildSlotsWithCar(request, TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, [], null);
        (List<AutoSlot> with, List<double> car) = AutoPlanService.BuildSlotsWithCar(request, TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, [], [window]);

        with.Count.ShouldBe(without.Count);
        noCar.Sum().ShouldBe(0);
        // Two nights are inside two days from Wednesday noon: 23:30 to 03:30 on the 2nd-3rd and on the 3rd-4th (to midnight only).
        // So 4 h from the 2nd, and 30 minutes from the 3rd at 23:30 to midnight.
        car.Sum().ShouldBe(7 * 4 + 7 * 0.5, 1e-9);
        for (int i = 0; i < with.Count; i++)
        {
            bool inWindow = car[i] > 0;
            with[i].CarCharging.ShouldBe(inWindow);
            // The planner multiplies use by its margin, so what it sees is exactly the car's energy on top.
            (with[i].LoadKwh - without[i].LoadKwh).ShouldBe(car[i] / AutoPlanner.LoadMargin, 1e-9);
            with[i].ImportPence.ShouldBe(without[i].ImportPence);
        }

        with.Where(s => s.CarCharging).Select(s => s.Start).First().ShouldBe(new DateTimeOffset(2026, 12, 2, 23, 30, 0, TimeSpan.Zero));
    }

    [TestMethod]
    public void WhereADispatchOrARunningChargeAlreadyCoversASlot_TheWindowStillAddsItsEnergyOnce()
    {
        ExpectedCarChargeDto window = Window(Days.Everyday, "23:30", "03:30", kw: 7);
        // Octopus has planned 00:00 to 01:00; the window would otherwise charge through it too.
        List<(DateTimeOffset Start, DateTimeOffset End)> dispatches = [(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 3, 1, 0, 0, TimeSpan.Zero))];

        (List<AutoSlot> slots, List<double> car) = AutoPlanService.BuildSlotsWithCar(Request(Noon), TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, dispatches, [window]);

        // The dispatch adds no energy to use, so the window supplies the kWh, once, in the hour it covers too: all 4 h, plus the
        // half hour on the next night.
        car.Sum().ShouldBe(7 * 4 + 7 * 0.5, 1e-9);
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i].Start >= dispatches[0].Start && slots[i].Start < dispatches[0].End)
            {
                car[i].ShouldBe(3.5, 1e-9);
                slots[i].CarCharging.ShouldBeTrue();
                slots[i].ImportPence.ShouldBe(7.6);
            }
        }

        // And it is the same as with no dispatch at all (the dispatch only flags the slot and prices it cheap).
        (List<AutoSlot> noDispatch, List<double> noDispatchCar) = AutoPlanService.BuildSlotsWithCar(Request(Noon), TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, [], [window]);
        noDispatchCar.ShouldBe(car);
        slots.Select(s => s.LoadKwh).ShouldBe(noDispatch.Select(s => s.LoadKwh));

        // A charge running right now covers the first slot only.
        DateTimeOffset duringWindow = new(2026, 12, 2, 23, 40, 0, TimeSpan.Zero);
        (List<AutoSlot> running, List<double> runningCar) = AutoPlanService.BuildSlotsWithCar(Request(duringWindow, carNow: true), TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, [], [window]);
        runningCar[0].ShouldBe(7.0 / 3, 1e-9);
        running[0].CarCharging.ShouldBeTrue();
        runningCar[1].ShouldBe(3.5, 1e-9);
    }

    [TestMethod]
    public void WithNoWindows_BuildSlotsIsExactlyWhatItWas()
    {
        List<AutoSlot> plain = AutoPlanService.BuildSlots(Request(Noon), TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, []);
        List<AutoSlot> empty = AutoPlanService.BuildSlots(Request(Noon), TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, [], []);

        empty.ShouldBe(plain);
    }

    [TestMethod]
    public void TheHourlyPoints_CarryTheCarsEnergy_InsideTheUse()
    {
        ExpectedCarChargeDto window = Window(Days.Everyday, "23:30", "03:30", kw: 7);
        AutoProjection projection = ProjectionFor([window]);

        List<BatteryProjectionPointDto> points = ProjectionPoints.Hourly(projection, 20.4);

        points.Sum(p => p.CarKwh).ShouldBe(projection.CarKwh!.Sum(), 0.01);
        points.Single(p => p.At == "2026-12-03T01:00:00.0000000Z").CarKwh.ShouldBe(7, 1e-9);
        points.Single(p => p.At == "2026-12-03T01:00:00.0000000Z").LoadKwh.ShouldBeGreaterThan(7);
        points.Single(p => p.At == "2026-12-03T10:00:00.0000000Z").CarKwh.ShouldBe(0);

        ProjectionPoints.Hourly(ProjectionFor(null), 20.4).Sum(p => p.CarKwh).ShouldBe(0);
    }

    private static AutoProjection ProjectionFor(List<ExpectedCarChargeDto>? windows)
    {
        (List<AutoSlot> slots, List<double> car) = AutoPlanService.BuildSlotsWithCar(Request(Noon), TimeZoneInfo.Utc, 2, NoPast, NoPast, NoHours, NoHours, [], windows);
        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 4.08, 5, 8, 3.68), 10.2);
        return new AutoProjection(slots, plan, Noon, windows == null ? null : car);
    }

    // ----- The setting as it travels: browser -> Functions -> app -----

    [TestMethod]
    public void TheWindows_SurviveTheFunctionsAppAndReachTheNetDaemonApp()
    {
        // As the frontend sends it: camelCase, the days as the flags number, a null rate.
        const string fromBrowser = """
            { "carCharger": { "chargerCurrentSensorId": "sensor.car_current", "expectedCharging": [
              { "id": "a1", "days": 127, "start": "23:30", "end": "05:30", "kw": null, "kwh": 20 },
              { "id": "b2", "days": 96, "start": "10:00", "end": "12:00", "kw": 3.7, "kwh": null } ] },
              "heating": { "boilerControlPath": 1 } }
            """;

        HomeAssistant.Functions.Models.DeviceSettingsDto? stored = System.Text.Json.JsonSerializer.Deserialize<HomeAssistant.Functions.Models.DeviceSettingsDto>(
            fromBrowser, HomeAssistant.Functions.JsonConfiguration.CreateOptions());
        stored!.CarCharger!.ExpectedCharging!.Count.ShouldBe(2);
        string saved = System.Text.Json.JsonSerializer.Serialize(stored, HomeAssistant.Functions.JsonConfiguration.CreateOptions());

        // The app reads it with plain case-insensitive options.
        DeviceSettingsDto? read = System.Text.Json.JsonSerializer.Deserialize<DeviceSettingsDto>(saved,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        List<ExpectedCarChargeDto> windows = read!.CarCharger!.ExpectedCharging!;
        read.CarCharger.ChargerCurrentSensorId.ShouldBe("sensor.car_current");
        windows.Count.ShouldBe(2);
        windows[0].Days.ShouldBe(Days.Everyday);
        windows[0].Start.ShouldBe("23:30");
        windows[0].End.ShouldBe("05:30");
        windows[0].Kw.ShouldBeNull();
        windows[0].Kwh.ShouldBe(20);
        windows[1].Days.ShouldBe(Days.Weekends);
        windows[1].Kw.ShouldBe(3.7);
    }

    // ----- The service: the projection has the car, the plan does not -----

    private static AutoPlanService MakeService(List<ExpectedCarChargeDto>? windows)
    {
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(Task.FromResult<DeviceSettingsDto?>(new DeviceSettingsDto
        {
            CarCharger = new CarChargerSettingsDto { ExpectedCharging = windows },
        }));
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        return new AutoPlanService(sunlight, Substitute.For<IEnergyHistoryApiClient>(),
            new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<IHaContext>(), settings, new WebSynchronisationConfiguration(), time, Substitute.For<ILogger<AutoPlanService>>());
    }

    [TestMethod]
    public async Task TheProjectionIncludesTheWindows_ButThePlanTheControllerFollowsDoesNot()
    {
        List<ExpectedCarChargeDto> windows = [Window(Days.Everyday, "23:30", "03:30", kw: 7)];
        AutoPlanService withWindows = MakeService(windows);
        AutoPlanService withoutWindows = MakeService(null);

        AutoProjection? projection = await withWindows.GetProjectionAsync(Request(Noon), force: true);
        AutoProjection? bare = await withoutWindows.GetProjectionAsync(Request(Noon), force: true);
        AutoPlan? plan = await withWindows.GetPlanAsync(Request(Noon), force: true);
        AutoPlan? barePlan = await withoutWindows.GetPlanAsync(Request(Noon), force: true);

        projection.ShouldNotBeNull();
        projection.CarKwh.ShouldNotBeNull();
        projection.CarKwh.Sum().ShouldBeGreaterThan(0);
        bare!.CarKwh.ShouldBeNull();
        projection.Slots.Count(s => s.CarCharging).ShouldBeGreaterThan(0);

        plan!.Slots.Sum(s => s.LoadKwh).ShouldBe(barePlan!.Slots.Sum(s => s.LoadKwh), 1e-9);
        plan.Slots.Sum(s => s.ImportKwh).ShouldBe(barePlan.Slots.Sum(s => s.ImportKwh), 1e-9);
    }
}
