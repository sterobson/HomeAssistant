using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System.Reactive.Concurrency;

namespace HomeAssistant.Tests;

/// <summary>
/// The prices pushed to the website when the live rate sensor differs from Octopus's published rates, with 2026-12-02's
/// real times: a 30-minute dispatch 10:30 to 11:00 on Intelligent Octopus Go, 7.6p against 35.6164p, the app told at
/// 10:30:02 and again at 11:00:02. The page showed the cheap price to 11:30 because the override's end was guessed at an
/// hour, nothing was pushed when the rate went back at 11:00, and the next hourly push would have dropped the override.
/// </summary>
[TestClass]
public class RateOverridePricingTests
{
    private const double Cheap = 7.6;
    private const double Day = 35.6164;

    private sealed class Rig
    {
        public required ElectricityRatePushService Sut { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required IElectricityRatesReader Rates { get; init; }
        public required List<List<PricingSlot>> Pushed { get; init; }
        public required List<string> PushedDates { get; init; }
        public required List<(string Date, List<PricingSlot> Slots)> PublishedPushed { get; init; }
        public required List<NumericHistoryEntry> SensorHistory { get; set; }
        public Exception? HistoryFails { get; set; }
    }

    private const string SensorId = "sensor.import_rate";

    /// <summary>A recorder reading of the import-rate sensor, in £/kWh, at a UTC time today.</summary>
    private static NumericHistoryEntry Reading(int hour, int minute, int second, double poundsPerKwh) => new()
    {
        LastChanged = new DateTime(2026, 12, 2, hour, minute, second, DateTimeKind.Utc), State = poundsPerKwh
    };

    private static Rig Build(bool homeAssistantKnowsTheDispatch, List<NumericHistoryEntry>? sensorHistory = null, Exception? historyFails = null)
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 10, 30, 2, TimeSpan.Zero));

        IElectricityRatesReader rates = Substitute.For<IElectricityRatesReader>();
        List<EnergyRate> published =
        [
            new EnergyRate { StartTimeUtc = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), EndTimeUtc = new DateTime(2026, 12, 2, 5, 30, 0, DateTimeKind.Utc), RateIncVat = Cheap },
            new EnergyRate { StartTimeUtc = new DateTime(2026, 12, 2, 5, 30, 0, DateTimeKind.Utc), EndTimeUtc = new DateTime(2026, 12, 2, 23, 30, 0, DateTimeKind.Utc), RateIncVat = Day },
            new EnergyRate { StartTimeUtc = new DateTime(2026, 12, 2, 23, 30, 0, DateTimeKind.Utc), EndTimeUtc = new DateTime(2026, 12, 3, 5, 30, 0, DateTimeKind.Utc), RateIncVat = Cheap },
        ];
        List<EnergyRate> export =
        [
            new EnergyRate { StartTimeUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), EndTimeUtc = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc), RateIncVat = 12 },
        ];
        rates.GetElectricityImportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(published);
        rates.GetElectricityExportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(export);
        rates.GetCurrentElectricityImportRateAsync().Returns(new EnergyRate
        {
            StartTimeUtc = new DateTime(2026, 12, 2, 5, 30, 0, DateTimeKind.Utc), EndTimeUtc = new DateTime(2026, 12, 2, 23, 30, 0, DateTimeKind.Utc), RateIncVat = Day
        });

        List<EnergyRate> halfHours = [];
        for (int i = 0; i < 96; i++)
        {
            DateTime start = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc).AddMinutes(30 * i);
            int ofDay = i % 48;
            bool cheap = ofDay < 11 || ofDay == 21 || ofDay >= 47;
            halfHours.Add(new EnergyRate { StartTimeUtc = start, EndTimeUtc = start.AddMinutes(30), RateIncVat = cheap ? Cheap : Day });
        }

        rates.GetDispatchAwareImportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>())
            .Returns(homeAssistantKnowsTheDispatch ? halfHours : []);

        IBatteryPricingApiClient client = Substitute.For<IBatteryPricingApiClient>();
        List<List<PricingSlot>> pushed = [];
        List<string> dates = [];
        client.PostPricingAsync(Arg.Any<string>(), Arg.Do<string>(d => dates.Add(d)), Arg.Do<List<PricingSlot>>(s => pushed.Add([.. s.Select(x => new PricingSlot
        {
            TimeMinutes = x.TimeMinutes, ImportPrice = x.ImportPrice, ExportPrice = x.ExportPrice
        })]))).Returns(Task.CompletedTask);

        List<(string Date, List<PricingSlot> Slots)> publishedPushed = [];
        client.PostPublishedPricingAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<List<PricingSlot>>()).Returns(call =>
        {
            publishedPushed.Add((call.ArgAt<string>(1), [.. call.ArgAt<List<PricingSlot>>(2).Select(x => new PricingSlot
            {
                TimeMinutes = x.TimeMinutes, ImportPrice = x.ImportPrice, ExportPrice = x.ExportPrice
            })]));
            return Task.CompletedTask;
        });

        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(new DeviceSettingsDto { Battery = new BatterySettingsDto { ElectricityRateSensorId = SensorId } });

        // What the recorder holds of the sensor; none by default, which is a day with nothing recorded.
        IEnergyRateHistoryReader history = Substitute.For<IEnergyRateHistoryReader>();
        Rig? built = null;
        history.GetAsync(SensorId, false, Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(call =>
        {
            if (built?.HistoryFails != null) throw built.HistoryFails;
            return Task.FromResult(new EnergyRateHistory { Entries = built?.SensorHistory ?? [] });
        });

        ElectricityRatePushService sut = new(
            Substitute.For<IScheduler>(), rates, Substitute.For<IElectricityMeter>(), client,
            new WebSynchronisationConfiguration { HouseId = "test-house" }, null!, settings,
            time, NullLogger<ElectricityRatePushService>.Instance, Substitute.For<IGracefulShutdownService>(), history);

        built = new Rig { Sut = sut, Time = time, Rates = rates, Pushed = pushed, PushedDates = dates, PublishedPushed = publishedPushed, SensorHistory = sensorHistory ?? [], HistoryFails = historyFails };
        return built;
    }

    private static double ImportAt(List<PricingSlot> slots, int minute) =>
        slots.Where(s => s.TimeMinutes <= minute).OrderBy(s => s.TimeMinutes).Last().ImportPrice;

    [TestMethod]
    public async Task ADispatchOverride_IsPushedAndEndsWhenTheDispatchDoes()
    {
        Rig rig = Build(homeAssistantKnowsTheDispatch: true);

        await rig.Sut.HandleRateChangeAsync(0.076);

        rig.Pushed.Count.ShouldBe(1);
        List<PricingSlot> slots = rig.Pushed[^1];
        ImportAt(slots, 10 * 60 + 30).ShouldBe(Cheap);
        ImportAt(slots, 10 * 60 + 59).ShouldBe(Cheap);
        ImportAt(slots, 11 * 60).ShouldBe(Day);
        ImportAt(slots, 11 * 60 + 15).ShouldBe(Day);
    }

    [TestMethod]
    public async Task WhenTheRateGoesBack_AnOverrideGuessedTooLong_IsEndedAndThePricesPushedAgain()
    {
        // Home Assistant did not know the dispatch at 10:30, so the override was guessed at an hour (to 11:30).
        Rig rig = Build(homeAssistantKnowsTheDispatch: false);
        await rig.Sut.HandleRateChangeAsync(0.076);
        ImportAt(rig.Pushed[^1], 11 * 60 + 15).ShouldBe(Cheap, "the guess: cheap until 11:30");

        // 11:00:02: the sensor is back to the published rate.
        rig.Time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 11, 0, 2, TimeSpan.Zero));
        await rig.Sut.HandleRateChangeAsync(0.356164);

        rig.Pushed.Count.ShouldBe(2, "the day's prices are pushed again");
        List<PricingSlot> slots = rig.Pushed[^1];
        ImportAt(slots, 10 * 60 + 45).ShouldBe(Cheap, "what was paid in the dispatch stays");
        ImportAt(slots, 11 * 60).ShouldBe(Day);
        ImportAt(slots, 11 * 60 + 15).ShouldBe(Day);
    }

    [TestMethod]
    public async Task TheRateGoingBackWithNoOverrideBeforeIt_PushesNothing()
    {
        Rig rig = Build(homeAssistantKnowsTheDispatch: true);

        await rig.Sut.HandleRateChangeAsync(0.356164);

        rig.Pushed.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ADayWithAnOverride_AlsoGetsItsPublishedRates_SoThePageCanRepeatThosePastTheStoredDays()
    {
        Rig rig = Build(homeAssistantKnowsTheDispatch: true);

        await rig.Sut.HandleRateChangeAsync(0.076);

        rig.PublishedPushed.Count.ShouldBe(1);
        rig.PublishedPushed[0].Date.ShouldBe("2026-12-02");
        ImportAt(rig.PublishedPushed[0].Slots, 10 * 60 + 45).ShouldBe(Day, "the published copy has no dispatch in it");
        ImportAt(rig.Pushed[^1], 10 * 60 + 45).ShouldBe(Cheap, "the day's own prices still do");
    }

    [TestMethod]
    public async Task ADayWithNoOverride_GetsNoPublishedCopy()
    {
        Rig rig = Build(homeAssistantKnowsTheDispatch: true);

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        rig.Pushed.Count.ShouldBe(1);
        rig.PublishedPushed.ShouldBeEmpty();
    }

    [TestMethod]
    public void ThePublishedKey_IsTheDateWithASuffix_AsTheWebsiteBuildsIt()
    {
        BatteryPricingApiClient.PublishedKey("2026-12-02").ShouldBe("2026-12-02-published");
    }

    [TestMethod]
    public async Task TheHourlyPush_KeepsTheDaysOverrides()
    {
        Rig rig = Build(homeAssistantKnowsTheDispatch: true);
        await rig.Sut.HandleRateChangeAsync(0.076);
        rig.Time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 11, 29, 0, TimeSpan.Zero));

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        List<PricingSlot> slots = rig.Pushed[^1];
        ImportAt(slots, 10 * 60 + 45).ShouldBe(Cheap, "the published rates alone would say 35.6p there");
        ImportAt(slots, 11 * 60 + 15).ShouldBe(Day);
    }

    /// <summary>The sensor's day on 2026-12-02 as the recorder has it: two dispatches, 10:30 to 11:00 and 12:00 to 12:30.</summary>
    private static List<NumericHistoryEntry> TheRealMorning() =>
    [
        Reading(0, 0, 0, 0.076), Reading(5, 30, 46, 0.356164), Reading(10, 30, 2, 0.076), Reading(11, 0, 2, 0.356164),
        Reading(12, 0, 4, 0.076), Reading(12, 30, 4, 0.356164)
    ];

    [TestMethod]
    public async Task AfterARestart_TodaysDispatchesAreRebuiltFromTheSensorsHistory_NotWipedByTheFirstPush()
    {
        // The app restarted at 15:18 on 2026-12-02 and its first push stored the published rates over the morning's dispatches.
        Rig rig = Build(homeAssistantKnowsTheDispatch: true, TheRealMorning());
        rig.Time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 15, 19, 0, TimeSpan.Zero));

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        List<PricingSlot> slots = rig.Pushed[^1];
        ImportAt(slots, 3 * 60).ShouldBe(Cheap);
        ImportAt(slots, 5 * 60 + 30).ShouldBe(Day);
        ImportAt(slots, 10 * 60 + 29).ShouldBe(Day);
        ImportAt(slots, 10 * 60 + 30).ShouldBe(Cheap, "the first dispatch");
        ImportAt(slots, 10 * 60 + 59).ShouldBe(Cheap);
        ImportAt(slots, 11 * 60).ShouldBe(Day);
        ImportAt(slots, 12 * 60 + 15).ShouldBe(Cheap, "the second dispatch");
        ImportAt(slots, 12 * 60 + 30).ShouldBe(Day);
        ImportAt(slots, 15 * 60).ShouldBe(Day);
        ImportAt(slots, 23 * 60 + 45).ShouldBe(Cheap);
        ImportAt(rig.PublishedPushed[0].Slots, 10 * 60 + 45).ShouldBe(Day, "the published copy has no dispatch in it");
    }

    [TestMethod]
    public async Task ADayWhereTheSensorNeverLeftThePublishedRates_RestoresNothingAndPushesNoPublishedCopy()
    {
        Rig rig = Build(homeAssistantKnowsTheDispatch: true,
            [Reading(0, 0, 0, 0.076), Reading(5, 30, 46, 0.356164)]);
        rig.Time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 15, 19, 0, TimeSpan.Zero));

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        ImportAt(rig.Pushed[^1], 10 * 60 + 45).ShouldBe(Day);
        rig.PublishedPushed.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ADispatchStillRunningAtTheRestart_IsRestoredAndEndsWhereHomeAssistantsHalfHoursSay()
    {
        Rig rig = Build(homeAssistantKnowsTheDispatch: true,
            [Reading(0, 0, 0, 0.076), Reading(5, 30, 46, 0.356164), Reading(10, 30, 2, 0.076)]);
        rig.Time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 10, 40, 0, TimeSpan.Zero));

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        List<PricingSlot> slots = rig.Pushed[^1];
        ImportAt(slots, 10 * 60 + 30).ShouldBe(Cheap);
        ImportAt(slots, 10 * 60 + 59).ShouldBe(Cheap);
        ImportAt(slots, 11 * 60).ShouldBe(Day, "the half hours say it stops at 11:00, not the one-hour guess");
    }

    [TestMethod]
    public async Task AnOverrideTheAppHeardLive_AndTheSameOneInTheRecorder_AreNotDoubledUp()
    {
        // 10:30:02: the app hears the sensor go cheap, and the recorder already shows it, so the push's restore finds it too.
        Rig rig = Build(homeAssistantKnowsTheDispatch: true,
            [Reading(0, 0, 0, 0.076), Reading(5, 30, 46, 0.356164), Reading(10, 30, 2, 0.076)]);
        await rig.Sut.HandleRateChangeAsync(0.076);
        List<PricingSlot> first = rig.Pushed[^1];

        rig.Time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 11, 29, 0, TimeSpan.Zero));
        rig.SensorHistory = [Reading(0, 0, 0, 0.076), Reading(5, 30, 46, 0.356164), Reading(10, 30, 2, 0.076), Reading(11, 0, 2, 0.356164)];
        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        ImportAt(first, 10 * 60 + 45).ShouldBe(Cheap);
        ImportAt(first, 11 * 60).ShouldBe(Day);
        rig.Pushed[^1].Select(s => (s.TimeMinutes, s.ImportPrice)).ShouldBe(first.Select(s => (s.TimeMinutes, s.ImportPrice)), "the same prices, no extra boundaries");
    }

    [TestMethod]
    public async Task WhenTheRecorderCannotBeRead_TheDaysPricesAreStillPushed_AndTheRestoreIsTriedAgainAtTheNextPush()
    {
        Rig rig = Build(homeAssistantKnowsTheDispatch: true, TheRealMorning(), historyFails: new InvalidOperationException("recorder down"));
        rig.Time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 15, 19, 0, TimeSpan.Zero));

        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));
        rig.Pushed.Count.ShouldBe(1);
        ImportAt(rig.Pushed[^1], 10 * 60 + 45).ShouldBe(Day, "the published rates alone, for now");

        rig.HistoryFails = null;
        rig.Time.SetSpecificDateTime(new DateTimeOffset(2026, 12, 2, 16, 19, 0, TimeSpan.Zero));
        await rig.Sut.PushPricingForDateAsync(new DateTime(2026, 12, 2));

        ImportAt(rig.Pushed[^1], 10 * 60 + 45).ShouldBe(Cheap);
    }

    [TestMethod]
    public void AShortGapBetweenTheSensorsChangeAndThePublishedBoundary_IsNotMistakenForAnOverride()
    {
        // The sensor reports the day rate at 05:30:46, a minute after Octopus's 05:30 boundary: minute 330 either way.
        List<PricingSlot> published =
        [
            new PricingSlot { TimeMinutes = 0, ImportPrice = Cheap, ExportPrice = 12 },
            new PricingSlot { TimeMinutes = 330, ImportPrice = Day, ExportPrice = 12 },
        ];

        List<(int Start, int End, double Pence)> runs = ElectricityRatePushService.OverrideRunsFromSensorHistory(
            [Reading(0, 0, 0, 0.076), Reading(5, 30, 46, 0.356164)], published, new DateTime(2026, 12, 2), 10 * 60);

        runs.ShouldBeEmpty();
    }
}
