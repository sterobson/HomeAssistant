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
/// The forecasts tuning themselves from how wrong they have been (owner, 2026-12-02): what a day measures, how far and how
/// fast the factors may move, when they hold, which days are ignored, and that the planner reads them.
/// </summary>
[TestClass]
public sealed class ForecastTuningTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    /// <summary>A day whose real use is <paramref name="useRatio"/> × the forecast and whose real solar is <paramref name="solarRatio"/> × it.</summary>
    private static TunedDay Day(int index, double useRatio = 1, double solarRatio = 1, double forecastSolarPerHour = 1, double forecastUsePerHour = 0.5,
        bool useUsable = true) => new()
    {
        Date = new DateOnly(2026, 11, 1).AddDays(index).ToString("yyyy-MM-dd"),
        ForecastSolar = [.. Enumerable.Repeat(forecastSolarPerHour, 24)],
        ForecastUse = [.. Enumerable.Repeat(forecastUsePerHour, 24)],
        ActualSolar = [.. Enumerable.Repeat(forecastSolarPerHour * solarRatio, 24)],
        ActualUse = [.. Enumerable.Repeat(forecastUsePerHour * useRatio, 24)],
        UseUsable = useUsable,
    };

    private static List<TunedDay> DaysOf(int count, double useRatio = 1, double solarRatio = 1) =>
        [.. Enumerable.Range(0, count).Select(i => Day(i, useRatio, solarRatio))];

    // ----- Measuring a day -----

    private static DayForecastRecord Record(string date = "2026-11-10", string madeAt = "2026-11-09T22:05:00Z", int hours = 24, bool boost = false) => new()
    {
        Date = date, MadeAt = madeAt, Solar = [.. Enumerable.Repeat(1.0, hours)], Use = [.. Enumerable.Repeat(0.5, hours)], HadUsageBoost = boost,
    };

    private static double?[] Hours(double value = 1, int missing = -1) =>
        [.. Enumerable.Range(0, 24).Select(h => h == missing ? (double?)null : value)];

    [TestMethod]
    public void AWholeDayForecastTheEveningBefore_IsMeasured()
    {
        TunedDay? day = ForecastTuning.Measure(Record(), Hours(1.2), Hours(0.6), carMeasured: true, London, out string? why);

        day.ShouldNotBeNull();
        why.ShouldBeNull();
        day.UseUsable.ShouldBeTrue();
        day.ActualSolarKwh.ShouldBe(28.8, 1e-9);
        day.ForecastUseKwh.ShouldBe(12, 1e-9);
    }

    [TestMethod]
    public void ADayWithGapsInTheHistory_IsIgnored()
    {
        ForecastTuning.Measure(Record(), Hours(1, missing: 14), Hours(), carMeasured: true, London, out string? solarGap).ShouldBeNull();
        ForecastTuning.Measure(Record(), Hours(), Hours(1, missing: 3), carMeasured: true, London, out string? useGap).ShouldBeNull();

        solarGap.ShouldContain("gaps");
        useGap.ShouldContain("gaps");
    }

    [TestMethod]
    public void AForecastThatDidNotCoverTheDay_OrWasMadeAfterItBegan_IsIgnored()
    {
        // 15 hours: a restart's partial "today" forecast.
        ForecastTuning.Measure(Record(hours: 15), Hours(), Hours(), true, London, out string? partial).ShouldBeNull();
        // Made at 08:00 on the day itself.
        ForecastTuning.Measure(Record(madeAt: "2026-11-10T08:00:00Z"), Hours(), Hours(), true, London, out string? late).ShouldBeNull();

        partial.ShouldContain("whole day");
        late.ShouldContain("before the day began");
    }

    [TestMethod]
    public void AGuessedCar_OrAUsageBoost_StopsTheDayCountingForUse_ButNotForSolar()
    {
        TunedDay guessed = ForecastTuning.Measure(Record(), Hours(), Hours(), carMeasured: false, London, out _)!;
        TunedDay boosted = ForecastTuning.Measure(Record(boost: true), Hours(), Hours(), carMeasured: true, London, out _)!;

        guessed.UseUsable.ShouldBeFalse();
        boosted.UseUsable.ShouldBeFalse();
        guessed.SolarUsable.ShouldBeTrue();

        // 13 such days plus 14 good ones: only the good ones are counted towards use.
        List<TunedDay> window = [.. Enumerable.Range(0, 14).Select(i => Day(i, useRatio: 1.0)), .. Enumerable.Range(14, 13).Select(i => Day(i, useRatio: 5.0, useUsable: false))];
        ForecastTuning.Target(ForecastFactors.Constants, window).Target.Use.ShouldBe(1.05, 1e-9);
    }

    // ----- Holding until there are enough days -----

    [TestMethod]
    public void WithFewerThanTheMinimumDays_NothingChanges()
    {
        TuningAdjustment adjustment = ForecastTuning.Adjust(ForecastFactors.Constants, DaysOf(ForecastTuning.MinimumDays - 1, useRatio: 0.8, solarRatio: 0.7));

        adjustment.Changed.ShouldBeFalse();
        adjustment.Next.ShouldBe(ForecastFactors.Constants);
        adjustment.Reasons.Single().ShouldContain("waiting");
    }

    [TestMethod]
    public void WithTheMinimumDays_ItStartsToMove()
    {
        TuningAdjustment adjustment = ForecastTuning.Adjust(ForecastFactors.Constants, DaysOf(ForecastTuning.MinimumDays, useRatio: 0.8, solarRatio: 0.7));

        adjustment.Changed.ShouldBeTrue();
        adjustment.Next.Use.ShouldBeLessThan(AutoPlanner.LoadMargin);
        adjustment.Next.SolarSunny.ShouldBeLessThan(AutoPlanner.SolarMargin);
    }

    [TestMethod]
    public void DaysWithTooLittleForecastToMeanAnything_DoNotCount()
    {
        // 14 days forecasting 0.05 kWh an hour of solar (1.2 kWh a day) and getting twice that: below the floor, so no solar tuning.
        List<TunedDay> dull = [.. Enumerable.Range(0, 20).Select(i => Day(i, solarRatio: 2, forecastSolarPerHour: 0.05))];

        ForecastTuning.Adjust(ForecastFactors.Constants, dull).Next.SolarSunny.ShouldBe(AutoPlanner.SolarMargin);
    }

    // ----- Where it aims, and how it gets there -----

    [TestMethod]
    public void TheUseFactor_IsTheMedianPlusTheSafetyBias()
    {
        // Ratios 0.90 to 1.10 in 21 steps: the median is 1.0.
        List<TunedDay> window = [.. Enumerable.Range(0, 21).Select(i => Day(i, useRatio: 0.9 + (0.01 * i)))];

        (ForecastFactors target, string why, _) = ForecastTuning.Target(ForecastFactors.Constants, window);

        target.Use.ShouldBe(Math.Round(1.0 * (1 + ForecastTuning.UseSafetyBias), 3), 1e-9);
        why.ShouldContain("median");
    }

    [TestMethod]
    public void TheMedian_IsNotMovedByOneVeryBadDay()
    {
        List<TunedDay> window = [.. Enumerable.Range(0, 20).Select(i => Day(i, useRatio: 1.0)), Day(20, useRatio: 4.0)];

        ForecastTuning.Target(ForecastFactors.Constants, window).Target.Use.ShouldBe(1.05, 1e-9);
    }

    [TestMethod]
    public void TheFactors_AreBounded()
    {
        ForecastFactors wild = ForecastTuning.Target(ForecastFactors.Constants, DaysOf(20, useRatio: 3, solarRatio: 5)).Target;
        ForecastFactors tiny = ForecastTuning.Target(ForecastFactors.Constants, DaysOf(20, useRatio: 0.2, solarRatio: 0.1)).Target;

        wild.Use.ShouldBe(ForecastTuning.UseMaximum);
        wild.SolarSunny.ShouldBe(ForecastTuning.SolarMaximum);
        wild.SolarDull.ShouldBe(ForecastTuning.SolarMaximum);
        tiny.Use.ShouldBe(ForecastTuning.UseMinimum);
        tiny.SolarSunny.ShouldBe(ForecastTuning.SolarMinimum);
        tiny.SolarDull.ShouldBe(ForecastTuning.SolarMinimum);
    }

    [TestMethod]
    public void ADayMovesTheFactorsByAtMostOneStep_AndKeepsMovingTowardsTheTarget()
    {
        List<TunedDay> window = DaysOf(20, useRatio: 0.8, solarRatio: 0.7);
        ForecastFactors factors = ForecastFactors.Constants;
        double previousUse = factors.Use, previousSolar = factors.SolarSunny;

        for (int day = 0; day < 40; day++)
        {
            factors = ForecastTuning.Adjust(factors, window).Next;
            Math.Abs(factors.Use - previousUse).ShouldBeLessThanOrEqualTo(ForecastTuning.MaximumStepPerDay + 1e-9);
            Math.Abs(factors.SolarSunny - previousSolar).ShouldBeLessThanOrEqualTo(ForecastTuning.MaximumStepPerDay + 1e-9);
            previousUse = factors.Use;
            previousSolar = factors.SolarSunny;
        }

        // Real use is 0.8 × the forecast: heading for 0.84 (bounded below by 0.9); solar 0.7.
        factors.Use.ShouldBe(ForecastTuning.UseMinimum);
        factors.SolarSunny.ShouldBe(0.7, 1e-9);
        factors.SolarDull.ShouldBe(0.7, 1e-9);
    }

    [TestMethod]
    public void TheFirstStepFromTheConstants_IsOneStep()
    {
        ForecastFactors next = ForecastTuning.Adjust(ForecastFactors.Constants, DaysOf(20, useRatio: 0.8, solarRatio: 0.7)).Next;

        next.Use.ShouldBe(AutoPlanner.LoadMargin - ForecastTuning.MaximumStepPerDay, 1e-9);
        next.SolarSunny.ShouldBe(AutoPlanner.SolarMargin - ForecastTuning.MaximumStepPerDay, 1e-9);
    }

    [TestMethod]
    public void SunnyAndDullDays_GetTheirOwnSolarFactors()
    {
        // Ten dull days (4 kWh forecast, 1.2× real) and ten sunny ones (20 kWh forecast, 0.9× real).
        List<TunedDay> window =
        [
            .. Enumerable.Range(0, 10).Select(i => Day(i, solarRatio: 1.2, forecastSolarPerHour: 4.0 / 24)),
            .. Enumerable.Range(10, 10).Select(i => Day(i, solarRatio: 0.9, forecastSolarPerHour: 20.0 / 24)),
        ];

        ForecastFactors target = ForecastTuning.Target(ForecastFactors.Constants, window).Target;

        target.SolarDull.ShouldBe(1.2, 1e-3);
        target.SolarSunny.ShouldBe(0.9, 1e-3);
        // The line between them is the median of the days' forecasts, so it follows the season.
        target.SunnyAboveKwh.ShouldBeInRange(4, 20.01);
        target.SolarFor(25).ShouldBe(target.SolarSunny);
        target.SolarFor(3).ShouldBe(target.SolarDull);
    }

    [TestMethod]
    public void AClassWithTooFewDays_UsesTheOverallRatio()
    {
        // 16 dull days at 1.2 and 4 sunny days at 0.5: the sunny class is too small to trust on its own.
        List<TunedDay> window =
        [
            .. Enumerable.Range(0, 16).Select(i => Day(i, solarRatio: 1.2, forecastSolarPerHour: 5.0 / 24)),
            .. Enumerable.Range(16, 4).Select(i => Day(i, solarRatio: 0.5, forecastSolarPerHour: 20.0 / 24)),
        ];

        ForecastFactors target = ForecastTuning.Target(ForecastFactors.Constants, window).Target;

        double all = window.Sum(d => d.ActualSolarKwh) / window.Sum(d => d.ForecastSolarKwh);
        target.SolarSunny.ShouldBe(Math.Round(all, 3), 1e-3);
    }

    [TestMethod]
    public void TheWindow_KeepsTheMostRecentDays_OneEach()
    {
        List<TunedDay> days = [.. Enumerable.Range(0, 40).Select(i => Day(i)), Day(39, useRatio: 2)];

        List<TunedDay> window = ForecastTuning.Window(days);

        window.Count.ShouldBe(ForecastTuning.WindowDays);
        window.Last().Date.ShouldBe(Day(39).Date);
        window.Last().ActualUseKwh.ShouldBe(Day(39, useRatio: 2).ActualUseKwh, 1e-9);
        window.First().Date.ShouldBe(Day(40 - ForecastTuning.WindowDays).Date);
    }

    [TestMethod]
    public void TheStatus_ReportsTheErrorBehindTheFactors()
    {
        List<TunedDay> window = DaysOf(20, useRatio: 1.2, solarRatio: 0.8);
        ForecastFactors factors = new(1.10, 0.95, 0.95, 0);

        ForecastTuningDto status = ForecastTuning.Status(factors, window, factors, enabled: true, []);

        status.Tuned.ShouldBeTrue();
        status.Days.ShouldBe(20);
        status.Use.BiasPercent.ShouldBe(20, 1e-9);
        status.Use.DailyErrorKwh.ShouldBe(2.4, 1e-9);
        // 1.1 × forecast is below 1.2 × forecast on every day.
        status.Use.PlanAtOrAbovePercent.ShouldBe(0);
        status.Solar.BiasPercent.ShouldBe(-20, 1e-9);
        ForecastTuning.Status(factors, window, factors, enabled: false, []).Tuned.ShouldBeFalse();
        ForecastTuning.Status(factors, DaysOf(3), factors, enabled: true, []).Tuned.ShouldBeFalse();
    }

    // ----- The planner reads the factors -----

    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);

    private static AutoPlanRequest Request(DateTimeOffset now) =>
        new(now, 50, AutoAction.SelfUse, 20, [new PricePoint(now.AddDays(-1), 7.6, 12)], [], _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private static IReadOnlyDictionary<DateOnly, double?[]> SevenDaysOf(double kwhPerHour) =>
        Enumerable.Range(1, 7).ToDictionary(k => DateOnly.FromDateTime(Noon.UtcDateTime).AddDays(-k), _ => Enumerable.Repeat<double?>(kwhPerHour, 24).ToArray());

    [TestMethod]
    public void TheSlots_UseTheUseFactorForTheCarAndBoostsToo_SoTheirEnergyComesBackExactly()
    {
        ForecastFactors factors = new(1.3, 1, 1, 0);
        List<ExpectedCarChargeDto> windows = [new() { Id = "a", Days = Days.Everyday, Start = "13:00", End = "14:00", Kw = 7 }];

        (List<AutoSlot> plain, _) = AutoPlanService.BuildSlotsWithCar(Request(Noon), TimeZoneInfo.Utc, 1, NoPast, SevenDaysOf(0.5), NoHours, NoHours, [], null, null, factors: factors);
        (List<AutoSlot> withCar, List<double> car) = AutoPlanService.BuildSlotsWithCar(Request(Noon), TimeZoneInfo.Utc, 1, NoPast, SevenDaysOf(0.5), NoHours, NoHours, [], windows, null, factors: factors);

        for (int i = 0; i < plain.Count; i++)
        {
            // What the planner will plan with is the slot's use × the margin: the car's energy must be exactly the car's.
            ((withCar[i].LoadKwh - plain[i].LoadKwh) * factors.Use).ShouldBe(car[i], 1e-9);
        }

        car.Sum().ShouldBe(7, 1e-9);
    }

    [TestMethod]
    public void TheSolar_IsScaledByTheDaysSunnyOrDullFactor()
    {
        // Seven days of 1 kWh an hour solar (24 kWh a day forecast): above the line, so "sunny".
        ForecastFactors sunnyIsLow = new(1.1, 0.8, 1.2, 10);
        ForecastFactors dullIsLow = new(1.1, 0.8, 1.2, 100);

        List<AutoSlot> bare = AutoPlanService.BuildSlots(Request(Noon), TimeZoneInfo.Utc, 1, SevenDaysOf(1), SevenDaysOf(0.5), NoHours, NoHours, []);
        List<AutoSlot> sunny = AutoPlanService.BuildSlots(Request(Noon), TimeZoneInfo.Utc, 1, SevenDaysOf(1), SevenDaysOf(0.5), NoHours, NoHours, [], null, null, factors: sunnyIsLow);
        List<AutoSlot> dull = AutoPlanService.BuildSlots(Request(Noon), TimeZoneInfo.Utc, 1, SevenDaysOf(1), SevenDaysOf(0.5), NoHours, NoHours, [], null, null, factors: dullIsLow);

        bare[0].SolarKwh.ShouldBeGreaterThan(0);
        sunny[0].SolarKwh.ShouldBe(bare[0].SolarKwh * 0.8, 1e-9);
        dull[0].SolarKwh.ShouldBe(bare[0].SolarKwh * 1.2, 1e-9);
        // Without factors the slots are as they always were.
        AutoPlanService.BuildSlots(Request(Noon), TimeZoneInfo.Utc, 1, SevenDaysOf(1), SevenDaysOf(0.5), NoHours, NoHours, [], null, null, factors: ForecastFactors.Constants)[0]
            .SolarKwh.ShouldBe(bare[0].SolarKwh, 1e-9);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class FixedFactors(ForecastFactors factors) : IForecastTuning
    {
        public Task<ForecastFactors> GetFactorsAsync() => Task.FromResult(factors);

        public ForecastTuningDto? Status => null;

        public Task RunAsync(IAutoPlanService plans, DateTimeOffset now) => Task.CompletedTask;
    }

    private static AutoPlanService MakePlanner(IForecastTuning? tuning)
    {
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(Task.FromResult<DeviceSettingsDto?>(new DeviceSettingsDto()));
        return new AutoPlanService(sunlight, Substitute.For<IEnergyHistoryApiClient>(),
            new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<IHaContext>(), settings, new WebSynchronisationConfiguration(), new FixedTime(Noon), Substitute.For<ILogger<AutoPlanService>>(), tuning);
    }

    [TestMethod]
    public async Task ThePlanAndTheProjection_PlanHouseUseWithTheTunedUseFactor()
    {
        // With no history every hour is the default 0.6 kWh, so a half hour holds 0.3 kWh before the margin (slot 0 is the part half hour left of 12:10).
        foreach (bool projection in new[] { false, true })
        {
            AutoPlanService constants = MakePlanner(null);
            AutoPlanService tuned = MakePlanner(new FixedFactors(new ForecastFactors(1.3, 1, 1, 0)));

            AutoPlan? before = projection ? (await constants.GetProjectionAsync(Request(Noon), true))?.Plan : await constants.GetPlanAsync(Request(Noon), true);
            AutoPlan? after = projection ? (await tuned.GetProjectionAsync(Request(Noon), true))?.Plan : await tuned.GetPlanAsync(Request(Noon), true);

            before.ShouldNotBeNull();
            after.ShouldNotBeNull();
            before.Slots[1].LoadKwh.ShouldBe(0.3 * AutoPlanner.LoadMargin, 1e-9);
            after.Slots[1].LoadKwh.ShouldBe(0.3 * 1.3, 1e-9);
        }
    }

    [TestMethod]
    public async Task AFailingTuner_LeavesThePlannerOnTheConstants()
    {
        IForecastTuning broken = Substitute.For<IForecastTuning>();
        broken.GetFactorsAsync().Returns<Task<ForecastFactors>>(_ => throw new InvalidOperationException("boom"));

        AutoPlan? plan = await MakePlanner(broken).GetPlanAsync(Request(Noon), true);

        plan.ShouldNotBeNull();
        plan.Slots[1].LoadKwh.ShouldBe(0.3 * AutoPlanner.LoadMargin, 1e-9);
    }

    [TestMethod]
    public void AScenario_TakesTheCarOutAtTheMarginTheSlotsWereBuiltWith()
    {
        AutoSlot slot = new(Noon, 0.5, 10, 5, 0, 0.3 + (1.0 / 1.3), false, true, new SlotRule.Free());

        List<AutoSlot> scaled = new ProjectionScenario(2, 1, true).Apply([slot], [1.0], loadMargin: 1.3);

        scaled[0].LoadKwh.ShouldBe((0.3 * 2) + (1.0 / 1.3), 1e-9);
    }

    // ----- The service: recording, measuring, adjusting, switching off -----

    private sealed class MemoryStore : IForecastTuningStore
    {
        public ForecastTuningState? Saved { get; private set; }

        public ForecastTuningState? Loaded { get; set; }

        public ForecastTuningState? Load() => Loaded;

        public void Save(ForecastTuningState state) => Saved = state;
    }

    private static (ForecastTuningService Sut, MemoryStore Store, FixedTime Time, IAutoPlanService Plans, IDeviceSettingsPersistenceService Settings) CreateService(
        DateTimeOffset now, bool? tuningSetting = null, bool? solarSetting = null)
    {
        MemoryStore store = new();
        FixedTime time = new(now);
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(_ => Task.FromResult<DeviceSettingsDto?>(new DeviceSettingsDto { Battery = new BatterySettingsDto { ForecastTuning = tuningSetting, ForecastTuningSolar = solarSetting } }));
        IAutoPlanService plans = Substitute.For<IAutoPlanService>();
        plans.GetRawDayForecastAsync(Arg.Any<DateOnly>(), Arg.Any<DateTimeOffset>()).Returns(call =>
        {
            DateOnly day = call.Arg<DateOnly>();
            return Task.FromResult<DayForecastRecord?>(new DayForecastRecord
            {
                Date = day.ToString("yyyy-MM-dd"), MadeAt = call.Arg<DateTimeOffset>().UtcDateTime.ToString("O"),
                Solar = [.. Enumerable.Repeat(1.0, 24)], Use = [.. Enumerable.Repeat(0.5, 24)],
            });
        });
        return (new ForecastTuningService(store, settings, time, Substitute.For<ILogger<ForecastTuningService>>()), store, time, plans, settings);
    }

    private static void RealDay(IAutoPlanService plans, double use, double solar, bool car = true) =>
        plans.GetDayActualsAsync(Arg.Any<DateOnly>()).Returns(Task.FromResult<DayActuals?>(new DayActuals(Hours(solar), Hours(use), car)));

    [TestMethod]
    public async Task TheEveningBefore_OnlyFrom2200_ItKeepsTomorrowsRawForecastOnce()
    {
        (ForecastTuningService sut, MemoryStore store, FixedTime time, IAutoPlanService plans, _) = CreateService(new DateTimeOffset(2026, 12, 2, 21, 30, 0, TimeSpan.Zero));

        await sut.RunAsync(plans, time.Now);
        await plans.DidNotReceive().GetRawDayForecastAsync(Arg.Any<DateOnly>(), Arg.Any<DateTimeOffset>());

        time.Now = new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero);
        await sut.RunAsync(plans, time.Now);
        await sut.RunAsync(plans, time.Now.AddMinutes(15));

        await plans.Received(1).GetRawDayForecastAsync(new DateOnly(2026, 12, 3), Arg.Any<DateTimeOffset>());
        store.Saved!.Pending.Single().Date.ShouldBe("2026-12-03");
    }

    [TestMethod]
    public async Task AFinishedDay_IsMeasuredOnceTheHistoryHasItsLastHour_AndForgottenAsPending()
    {
        (ForecastTuningService sut, MemoryStore store, FixedTime time, IAutoPlanService plans, _) = CreateService(new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero));
        RealDay(plans, use: 0.6, solar: 1.2);
        await sut.RunAsync(plans, time.Now);

        // Just after midnight the day (the 3rd) has finished but its last hour may not have been pushed yet.
        time.Now = new DateTimeOffset(2026, 12, 4, 0, 20, 0, TimeSpan.Zero);
        await sut.RunAsync(plans, time.Now);
        store.Saved!.Days.ShouldBeEmpty();

        time.Now = new DateTimeOffset(2026, 12, 4, 1, 5, 0, TimeSpan.Zero);
        await sut.RunAsync(plans, time.Now);

        store.Saved!.Days.Single().Date.ShouldBe("2026-12-03");
        store.Saved.Days.Single().ActualUseKwh.ShouldBe(14.4, 1e-9);
        store.Saved.Pending.ShouldBeEmpty();
        sut.Status!.Days.ShouldBe(1);
    }

    [TestMethod]
    public async Task ADayWithAGapInTheHistory_IsDroppedAndNotCounted()
    {
        (ForecastTuningService sut, MemoryStore store, FixedTime time, IAutoPlanService plans, _) = CreateService(new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero));
        plans.GetDayActualsAsync(Arg.Any<DateOnly>()).Returns(Task.FromResult<DayActuals?>(new DayActuals(Hours(1, missing: 5), Hours(), true)));
        await sut.RunAsync(plans, time.Now);

        time.Now = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
        await sut.RunAsync(plans, time.Now);

        store.Saved!.Days.ShouldBeEmpty();
        store.Saved.Pending.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task HistoryThatCannotBeReadYet_LeavesTheDayPendingForTheNextTry()
    {
        (ForecastTuningService sut, MemoryStore store, FixedTime time, IAutoPlanService plans, _) = CreateService(new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero));
        plans.GetDayActualsAsync(Arg.Any<DateOnly>()).Returns(Task.FromResult<DayActuals?>(null));
        await sut.RunAsync(plans, time.Now);

        time.Now = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
        await sut.RunAsync(plans, time.Now);

        store.Saved!.Pending.Count.ShouldBe(1);
        store.Saved.Days.ShouldBeEmpty();
    }

    /// <summary>Runs the service night after night with real days of the given ratios; returns the factors after each morning.</summary>
    private static async Task<List<ForecastFactors>> RunNights(ForecastTuningService sut, FixedTime time, IAutoPlanService plans, int nights, double use, double solar)
    {
        RealDay(plans, use: 0.5 * use, solar: 1.0 * solar);
        List<ForecastFactors> factors = [];
        for (int n = 0; n < nights; n++)
        {
            time.Now = new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero).AddDays(n);
            await sut.RunAsync(plans, time.Now);
            time.Now = new DateTimeOffset(2026, 12, 3, 1, 5, 0, TimeSpan.Zero).AddDays(n);
            await sut.RunAsync(plans, time.Now);
            factors.Add(await sut.GetFactorsAsync());
        }

        return factors;
    }

    [TestMethod]
    public async Task TheServiceHoldsTheConstantsUntilEnoughDays_ThenMovesOneStepADay()
    {
        (ForecastTuningService sut, _, FixedTime time, IAutoPlanService plans, _) = CreateService(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

        List<ForecastFactors> factors = await RunNights(sut, time, plans, ForecastTuning.MinimumDays + 4, use: 0.8, solar: 0.7);

        // A night's forecast is measured the morning after its day ends, so after morning k (counting from 0) there are k
        // measured days: the constants until there are 14 of them, then one step a day.
        factors.Take(ForecastTuning.MinimumDays).ShouldAllBe(f => f == ForecastFactors.Constants);
        factors[ForecastTuning.MinimumDays].Use.ShouldBe(AutoPlanner.LoadMargin - ForecastTuning.MaximumStepPerDay, 1e-9);
        factors[ForecastTuning.MinimumDays + 1].Use.ShouldBe(AutoPlanner.LoadMargin - (2 * ForecastTuning.MaximumStepPerDay), 1e-9);
        for (int i = 1; i < factors.Count; i++)
        {
            Math.Abs(factors[i].Use - factors[i - 1].Use).ShouldBeLessThanOrEqualTo(ForecastTuning.MaximumStepPerDay + 1e-9);
        }

        sut.Status!.Tuned.ShouldBeTrue();
        sut.Status.Changes.ShouldNotBeEmpty();
        sut.Status.Changes[0].Reason.ShouldContain("Use factor");
    }

    [TestMethod]
    public async Task SwitchedOff_ThePlannerGetsTheConstants_ButTheMeasuringCarriesOn()
    {
        (ForecastTuningService sut, _, FixedTime time, IAutoPlanService plans, _) = CreateService(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero), tuningSetting: false);

        List<ForecastFactors> factors = await RunNights(sut, time, plans, ForecastTuning.MinimumDays + 3, use: 0.8, solar: 0.7);

        factors.ShouldAllBe(f => f == ForecastFactors.Constants);
        sut.Status!.Enabled.ShouldBeFalse();
        sut.Status.Tuned.ShouldBeFalse();
        sut.Status.UseFactor.ShouldBe(AutoPlanner.LoadMargin);
        sut.Status.Days.ShouldBe(ForecastTuning.MinimumDays + 2);
    }

    [TestMethod]
    public async Task AnUnreadableSettingOrAFailingPlanner_NeverThrows_AndKeepsTheFactors()
    {
        (ForecastTuningService sut, _, FixedTime time, IAutoPlanService plans, IDeviceSettingsPersistenceService settings) = CreateService(new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero));
        plans.GetRawDayForecastAsync(Arg.Any<DateOnly>(), Arg.Any<DateTimeOffset>()).Returns<Task<DayForecastRecord?>>(_ => throw new InvalidOperationException("boom"));

        await sut.RunAsync(plans, time.Now);
        settings.GetSettingsAsync().Returns<Task<DeviceSettingsDto?>>(_ => throw new InvalidOperationException("no settings"));

        (await sut.GetFactorsAsync()).ShouldBe(ForecastFactors.Constants);
        await sut.RunAsync(plans, time.Now);
    }

    [TestMethod]
    public async Task DamagedSavedFactors_AreReplacedByTheConstants()
    {
        (ForecastTuningService sut, MemoryStore store, _, _, _) = CreateService(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        store.Loaded = new ForecastTuningState { Factors = new ForecastFactors(double.NaN, 5, 0.1, -3) };

        (await sut.GetFactorsAsync()).ShouldBe(ForecastFactors.Constants);
    }

    [TestMethod]
    public async Task SavedFactors_AreUsedAfterARestart_SolarOnlyWhenTheOwnersSolarSwitchIsOn()
    {
        (ForecastTuningService sut, MemoryStore store, _, _, _) = CreateService(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        store.Loaded = new ForecastTuningState { Factors = new ForecastFactors(1.04, 0.93, 1.08, 12) };

        // Solar tuning is its own switch and off by default: use is tuned, solar stays as forecast.
        (await sut.GetFactorsAsync()).ShouldBe(new ForecastFactors(1.04, AutoPlanner.SolarMargin, AutoPlanner.SolarMargin, 0));
        sut.Status!.SolarEnabled.ShouldBeFalse();
        sut.Status.SolarSunnyFactor.ShouldBe(AutoPlanner.SolarMargin);

        (ForecastTuningService withSolar, MemoryStore store2, _, _, _) = CreateService(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero), solarSetting: true);
        store2.Loaded = new ForecastTuningState { Factors = new ForecastFactors(1.04, 0.93, 1.08, 12) };

        (await withSolar.GetFactorsAsync()).ShouldBe(new ForecastFactors(1.04, 0.93, 1.08, 12));
        withSolar.Status!.SolarEnabled.ShouldBeTrue();
    }

    [TestMethod]
    public async Task ADayWhoseHistoryCannotBeRead_IsNotRetriedOnEveryPass()
    {
        (ForecastTuningService sut, _, FixedTime time, IAutoPlanService plans, _) = CreateService(new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero));
        plans.GetDayActualsAsync(Arg.Any<DateOnly>()).Returns(Task.FromResult<DayActuals?>(null));
        await sut.RunAsync(plans, time.Now);

        time.Now = new DateTimeOffset(2026, 12, 4, 1, 5, 0, TimeSpan.Zero);
        for (int pass = 0; pass < 20; pass++)
        {
            await sut.RunAsync(plans, time.Now.AddSeconds(30 * pass));
        }

        await plans.Received(1).GetDayActualsAsync(Arg.Any<DateOnly>());

        // Half an hour later it tries again.
        await sut.RunAsync(plans, time.Now.Add(ForecastTuningService.MeasureRetryInterval).AddMinutes(1));
        await plans.Received(2).GetDayActualsAsync(Arg.Any<DateOnly>());
    }

    [TestMethod]
    public void TheState_SurvivesAJsonRoundTrip_FactorsDaysAndRecords()
    {
        ForecastTuningState state = new()
        {
            Factors = new ForecastFactors(1.05, 0.9, 1.1, 14.5),
            Target = new ForecastFactors(1.0, 0.88, 1.07, 14.5),
            Pending = [Record()],
            Days = [Day(0, useRatio: 0.9, solarRatio: 1.1)],
            LastAdjustedOn = "2026-12-02",
            Changes = [new TuningChangeDto { At = "2026-12-02T01:05:00.0000000Z", Reason = "Use factor 1.07 → 1.05" }],
            Handled = ["2026-12-03"],
        };

        ForecastTuningState? back = System.Text.Json.JsonSerializer.Deserialize<ForecastTuningState>(System.Text.Json.JsonSerializer.Serialize(state));

        back.ShouldNotBeNull();
        back.Factors.ShouldBe(state.Factors);
        back.Target.ShouldBe(state.Target);
        back.Pending.Single().Solar.Length.ShouldBe(24);
        back.Days.Single().ActualUseKwh.ShouldBe(state.Days[0].ActualUseKwh, 1e-9);
        back.Days.Single().UseUsable.ShouldBeTrue();
        back.LastAdjustedOn.ShouldBe("2026-12-02");
        back.Changes.Single().Reason.ShouldBe("Use factor 1.07 → 1.05");
        back.Handled.ShouldBe(["2026-12-03"]);
    }
}
