using HomeAssistant.apps.Energy;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-03, 13:44 UTC, right after a restart, the add-on logged "No electricity import rates available for 2026-10-31 to
/// 2026-11-23 05:30:04". The month price backfill (<see cref="BatteryHistoryBackfillService"/>) had asked for the whole of November,
/// the import sensor's recorder history started at 23 November 05:30:04 (Home Assistant keeps about ten days), and the Octopus reader only
/// reaches a week back, so nothing could price the first 22 days. It built them anyway: with no older rate, the first one it had stood in,
/// and 1-22 November were posted as one flat price (35.62p for the owner, no night window), as was every earlier month back to February
/// and every later day of the current month. HOME-ASSISTANT.md gotcha 55.
/// These drive the real rate-history reader and the real backfill, on the real shape of that history.
/// </summary>
[TestClass]
public sealed class PricingBackfillTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 13, 44, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task AfterARestart_OnlyTheDaysTheHistoryCoversAreRewritten_EachWithItsNightWindow()
    {
        Rig rig = Rig.Build();

        // The startup backfill: each of the last seven days in turn, today last.
        for (int day = 27; day <= 30; day++) await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 11, day), rig.Settings);
        for (int day = 1; day <= 3; day++) await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 12, day), rig.Settings);

        // 27 Nov to 2 Dec: six days. Today (3 Dec) is the push service's. Nothing else was touched: not 1-22 November, not 4-31 December.
        rig.Posted.Keys.ShouldBe(["2026-11-27", "2026-11-28", "2026-11-29", "2026-11-30", "2026-12-01", "2026-12-02"], ignoreOrder: true);

        foreach (KeyValuePair<string, List<PricingSlot>> day in rig.Posted)
        {
            day.Value.Select(s => (s.TimeMinutes, Math.Round(s.ImportPrice, 4))).ShouldBe(
                [(0, 7.6), (330, 35.6164), (1410, 7.6)], $"{day.Key} keeps its night window");
            day.Value.ShouldAllBe(s => Math.Abs(s.ExportPrice - 12.0) < 0.0001);
        }
    }

    [TestMethod]
    public async Task ADayBeforeTheHistoryBegins_IsNotPostedAsOneFlatPrice()
    {
        Rig rig = Rig.Build();

        // The month the old code rewrote in full from the 27th's request: day 10 is 13 days before the recorder's first state.
        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 11, 10), rig.Settings);

        rig.Posted.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ADayTheHistoryBeginsPartWayThrough_IsLeftAsItWas()
    {
        Rig rig = Rig.Build();

        // 23 Nov: the first import state is at 05:30:04, so 00:00 to 05:30 is unknown (it was 7.6p; the old code said 35.62p all day).
        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 11, 23), rig.Settings);

        rig.Posted.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task TodayAndLaterDays_AreNeverPosted()
    {
        Rig rig = Rig.Build();

        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 12, 3), rig.Settings);
        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 12, 4), rig.Settings);
        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 12, 31), rig.Settings);

        rig.Posted.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task TheRateReader_IsNeverAskedToFillWeeksItCannotPrice()
    {
        Rig rig = Rig.Build();

        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 11, 27), rig.Settings);

        // The request is for 27 Nov: the day and the day either side, from 26 Nov. It was 31 Oct to 23 Nov.
        DateTime earliest = new(2026, 11, 26, 0, 0, 0, DateTimeKind.Utc);
        await rig.Rates.DidNotReceive().GetElectricityImportRatesAsync(Arg.Is<DateTime>(from => from < earliest), Arg.Any<DateTime>());
        await rig.Rates.DidNotReceive().GetElectricityExportRatesAsync(Arg.Is<DateTime>(from => from < earliest), Arg.Any<DateTime>());
    }

    // ---- Stored history that was already good is never replaced with less (owner, 2026-12-03) ----

    private static PricingSlot Slot(int minute, double import, double export = 12) =>
        new() { TimeMinutes = minute, ImportPrice = import, ExportPrice = export };

    private static readonly List<PricingSlot> FiveDispatchPoints =
        [Slot(0, 7.6), Slot(330, 35.6164), Slot(943, 7.6), Slot(960, 35.6164), Slot(1140, 7.6)];

    [TestMethod]
    public async Task AStoredDayWithMorePoints_IsNotReplacedByARebuiltDayWithFewer()
    {
        Rig rig = Rig.Build();

        // 29 Nov as stored: the dispatches at 15:43 and 19:00 are in it. The rebuilt day (the sensor history is plain there) has three points.
        rig.Stored["2026-11-29"] = FiveDispatchPoints;
        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 11, 29), rig.Settings);

        rig.Posted.ShouldNotContainKey("2026-11-29");
    }

    [TestMethod]
    public async Task AStoredFlatDay_IsReplacedByTheRebuiltDay()
    {
        Rig rig = Rig.Build();

        rig.Stored["2026-11-29"] = [Slot(0, 35.62)];
        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 11, 29), rig.Settings);

        rig.Posted["2026-11-29"].Count.ShouldBe(3);
    }

    [TestMethod]
    public async Task AStoredDayWithAZeroPrice_IsCorrectedEvenWhenItHasMorePoints()
    {
        Rig rig = Rig.Build();

        // HOME-ASSISTANT.md gotcha 36: a 0p slot written while the sensor was unavailable.
        rig.Stored["2026-11-29"] = [Slot(0, 7.6), Slot(330, 35.6164), Slot(1050, 0), Slot(1410, 7.6)];
        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 11, 29), rig.Settings);

        rig.Posted["2026-11-29"].ShouldAllBe(s => s.ImportPrice > 0);
    }

    [TestMethod]
    public async Task WhenWhatIsStoredCannotBeRead_NothingIsReplaced()
    {
        Rig rig = Rig.Build();

        rig.Stored["2026-11-29"] = null;
        await rig.Sut.BackfillPricingAsync("h", new DateOnly(2026, 11, 29), rig.Settings);

        rig.Posted.ShouldBeEmpty();
    }

    [TestMethod]
    public void ThePricingRule_FillsGapsAndCorrects_ButNeverDropsPoints()
    {
        List<PricingSlot> three = [Slot(0, 7.6), Slot(330, 35.6), Slot(1410, 7.6)];

        StoredHistoryRules.PricingMayReplace([], three, out _).ShouldBeTrue("a gap is filled");
        StoredHistoryRules.PricingMayReplace([Slot(0, 35.6)], three, out _).ShouldBeTrue("a flat day is corrected");
        StoredHistoryRules.PricingMayReplace(three, three, out _).ShouldBeTrue("the same detail may correct values");
        StoredHistoryRules.PricingMayReplace(FiveDispatchPoints, three, out string reason).ShouldBeFalse("fewer points than stored");
        reason.ShouldContain("5 points");
        StoredHistoryRules.PricingMayReplace(three, [], out _).ShouldBeFalse("a blank day never replaces a stored one");
        StoredHistoryRules.PricingMayReplace(null, three, out _).ShouldBeFalse("unreadable");
    }

    [TestMethod]
    public void TheBatteryHistoryRule_KeepsADayWhoseStartTheReplacementHasLost()
    {
        DateTimeOffset midnight = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        List<DateTimeOffset> stored = [midnight.AddMinutes(5), midnight.AddHours(6), midnight.AddHours(23)];

        StoredHistoryRules.BatteryHistoryMayReplace([], [midnight.AddHours(18)], out _).ShouldBeTrue("nothing stored");
        StoredHistoryRules.BatteryHistoryMayReplace(stored, [midnight, midnight.AddHours(12)], out _).ShouldBeTrue("starts with the day");
        StoredHistoryRules.BatteryHistoryMayReplace(stored, [midnight.AddHours(18), midnight.AddHours(20)], out _).ShouldBeFalse("only the tail of the day");
        StoredHistoryRules.BatteryHistoryMayReplace(stored, [], out _).ShouldBeFalse("no points");
        StoredHistoryRules.BatteryHistoryMayReplace(null, [midnight], out _).ShouldBeFalse("unreadable");
    }

    [TestMethod]
    public async Task ADayTheRecorderHasOnlyTheTailOf_DoesNotReplaceTheStoredBatteryHistory()
    {
        Rig rig = Rig.Build();

        // The recorder lost the start of 28 Nov; the app stored the whole day when it was live.
        DateTimeOffset midnight = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
        rig.HistoryApi.GetStoredBatteryHistoryTimesAsync(Arg.Any<string>(), "2026-11-28")
            .Returns(Task.FromResult<List<DateTimeOffset>?>([midnight.AddMinutes(10), midnight.AddHours(8), midnight.AddHours(23)]));
        rig.BatteryStates.Add(new HistoryTextEntry { LastChanged = midnight.AddHours(18).UtcDateTime, State = "55" });
        rig.BatteryStates.Add(new HistoryTextEntry { LastChanged = midnight.AddHours(20).UtcDateTime, State = "48" });

        await rig.Sut.BackfillDateAsync("h", "2026-11-28", simplify: false);

        await rig.HistoryApi.DidNotReceive().ReplaceBatteryHistoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<List<BackfillPoint>>());
    }

    [TestMethod]
    public async Task ADayTheRecorderCoversFromItsStart_ReplacesTheStoredBatteryHistory()
    {
        Rig rig = Rig.Build();

        DateTimeOffset midnight = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
        rig.HistoryApi.GetStoredBatteryHistoryTimesAsync(Arg.Any<string>(), "2026-11-28")
            .Returns(Task.FromResult<List<DateTimeOffset>?>([midnight.AddMinutes(10), midnight.AddHours(8)]));
        rig.BatteryStates.Add(new HistoryTextEntry { LastChanged = midnight.UtcDateTime.AddHours(-1), State = "40" });
        rig.BatteryStates.Add(new HistoryTextEntry { LastChanged = midnight.AddHours(3).UtcDateTime, State = "55" });

        await rig.Sut.BackfillDateAsync("h", "2026-11-28", simplify: false);

        await rig.HistoryApi.Received(1).ReplaceBatteryHistoryAsync(Arg.Any<string>(), "2026-11-28", Arg.Any<List<BackfillPoint>>());
    }

    [TestMethod]
    public async Task WhenTheStoredBatteryHistoryCannotBeRead_NothingIsReplaced()
    {
        Rig rig = Rig.Build();

        DateTimeOffset midnight = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);
        rig.HistoryApi.GetStoredBatteryHistoryTimesAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(Task.FromResult<List<DateTimeOffset>?>(null));
        rig.BatteryStates.Add(new HistoryTextEntry { LastChanged = midnight.UtcDateTime.AddHours(-1), State = "40" });

        await rig.Sut.BackfillDateAsync("h", "2026-11-28", simplify: false);

        await rig.HistoryApi.DidNotReceive().ReplaceBatteryHistoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<List<BackfillPoint>>());
    }

    /// <summary>The rate sensors' recorder history as production's was on 2026-12-03: import from 23 Nov 05:30:04, export only from 2 Dec.</summary>
    private sealed class ScriptedHistory : HistoryService
    {
        private readonly Dictionary<string, List<HistoryTextEntry>> _states;

        public ScriptedHistory(Dictionary<string, List<HistoryTextEntry>> states)
            : base(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>())
        {
            _states = states;
        }

        public override Task<IReadOnlyList<HistoryTextEntry>> GetEntityTextHistory(string entityId, DateTime from, DateTime to)
        {
            List<HistoryTextEntry> all = _states[entityId];
            List<HistoryTextEntry> answer = [];

            // Home Assistant opens the answer with the state in force at the start, when it still has one.
            HistoryTextEntry? atStart = all.Where(e => e.LastChanged <= from).OrderBy(e => e.LastChanged).LastOrDefault();
            if (atStart != null)
            {
                answer.Add(new HistoryTextEntry { LastChanged = from, State = atStart.State });
            }

            answer.AddRange(all.Where(e => e.LastChanged > from && e.LastChanged < to));
            return Task.FromResult<IReadOnlyList<HistoryTextEntry>>(answer);
        }
    }

    private sealed class Rig
    {
        public required BatteryHistoryBackfillService Sut { get; init; }
        public required DeviceSettingsDto Settings { get; init; }
        public required IElectricityRatesReader Rates { get; init; }
        public required Dictionary<string, List<PricingSlot>> Posted { get; init; }
        public required Dictionary<string, List<PricingSlot>?> Stored { get; init; }
        public required IBatteryHistoryApiClient HistoryApi { get; init; }
        public required List<HistoryTextEntry> BatteryStates { get; init; }

        public static Rig Build()
        {
            List<HistoryTextEntry> import = [new() { LastChanged = new DateTime(2026, 11, 23, 5, 30, 4, DateTimeKind.Utc), State = "0.356164" }];
            for (DateTime day = new(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc); day < new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc); day = day.AddDays(1))
            {
                import.Add(new HistoryTextEntry { LastChanged = day.AddHours(23).AddMinutes(30), State = "0.076" });
                import.Add(new HistoryTextEntry { LastChanged = day.AddDays(1).AddHours(5).AddMinutes(30), State = "0.356164" });
            }

            // Nothing after "now" can have happened yet.
            import.RemoveAll(e => e.LastChanged > Now);

            List<HistoryTextEntry> batteryStates = [];
            List<HistoryTextEntry> export = [new() { LastChanged = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), State = "0.12" }];

            ScriptedHistory history = new(new Dictionary<string, List<HistoryTextEntry>>
            {
                ["sensor.import_rate"] = import,
                ["sensor.export_rate"] = export,
                ["sensor.battery"] = batteryStates,
            });

            // Octopus: import has nothing for the old weeks (the reader's cache is a week long), export is one open-ended record.
            IElectricityRatesReader rates = Substitute.For<IElectricityRatesReader>();
            rates.GetElectricityImportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns([]);
            rates.GetElectricityExportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(
            [
                new EnergyRate { StartTimeUtc = new DateTime(2024, 10, 26, 0, 0, 0, DateTimeKind.Utc), EndTimeUtc = DateTime.MaxValue, RateIncVat = 12 }
            ]);

            Dictionary<string, List<PricingSlot>> posted = [];
            Dictionary<string, List<PricingSlot>?> stored = [];
            IBatteryPricingApiClient client = Substitute.For<IBatteryPricingApiClient>();
            client.PostPricingAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Do<List<PricingSlot>>(_ => { }))
                .Returns(call =>
                {
                    posted[(string)call[1]] = PricingSlot.CopyOf((List<PricingSlot>)call[2]);
                    return Task.CompletedTask;
                });
            // A day with nothing scripted reads as nothing stored.
            client.GetPricingAsync(Arg.Any<string>(), Arg.Any<string>())
                .Returns(call => Task.FromResult(stored.TryGetValue((string)call[1], out List<PricingSlot>? slots) ? slots : []));

            IBatteryHistoryApiClient historyApi = Substitute.For<IBatteryHistoryApiClient>();
            historyApi.GetStoredBatteryHistoryTimesAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(Task.FromResult<List<DateTimeOffset>?>([]));

            FakeTimeProvider time = new();
            time.SetSpecificDateTime(new DateTimeOffset(Now, TimeSpan.Zero));

            DeviceSettingsDto settings = new()
            {
                Battery = new BatterySettingsDto { ElectricityRateSensorId = "sensor.import_rate", ExportRateSensorId = "sensor.export_rate", BatteryChargePercentSensorId = "sensor.battery" }
            };
            IDeviceSettingsPersistenceService deviceSettings = Substitute.For<IDeviceSettingsPersistenceService>();
            deviceSettings.GetSettingsAsync().Returns(settings);

            BatteryHistoryBackfillService sut = new(
                Substitute.For<ISignalRConnectionService>(),
                history,
                new EnergyRateHistoryReader(history, rates, NullLogger<EnergyRateHistoryReader>.Instance),
                deviceSettings,
                Substitute.For<IBatteryRulesPersistenceService>(),
                historyApi,
                client,
                new WebSynchronisationConfiguration { HouseId = "test-house" },
                time,
                NullLogger<BatteryHistoryBackfillService>.Instance);

            return new Rig
            {
                Sut = sut,
                Rates = rates,
                Posted = posted,
                Stored = stored,
                HistoryApi = historyApi,
                BatteryStates = batteryStates,
                Settings = settings
            };
        }
    }
}
