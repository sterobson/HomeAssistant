using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System.Reactive.Concurrency;

namespace HomeAssistant.Tests;

/// <summary>
/// Kevin's plan on 3 December 2026 (15 kWh battery, Octopus Flux) charged at 20:00 at the 25.6p day rate and did the same at random
/// times all week, with no solar. Octopus publishes Flux rates only up to 02:00 the next morning, so "tomorrow" arrived as one
/// record, 19:00 to 02:00 at the day rate: <c>PricingSlot.FromEnergyRatesExact</c> made it a single slot at minute 0 that the
/// planner held for the whole day, and every day after repeated that flat day. The planner then saw no cheap window and no peak
/// anywhere ahead. The prices below are the ones stored for his house that morning.
/// </summary>
[TestClass]
public sealed class PartiallyPublishedRatesTests
{
    private const double Day = 25.6271;
    private const double Night = 15.473;
    private const double Peak = 35.7813;
    private const double DayExport = 10.6377;
    private const double NightExport = 4.5162;
    private const double PeakExport = 29.0119;

    private static readonly DateTimeOffset SevenAm = new(2026, 12, 3, 7, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    private static DateTime Utc(int day, double hour) => new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc).AddHours(hour);

    /// <summary>Flux's daily blocks (UTC = local in December) for the given days, the last one cut at <paramref name="until"/>.</summary>
    private static List<EnergyRate> Flux(int firstDay, int lastDay, DateTime until, bool export)
    {
        List<EnergyRate> rates = [];
        (double Start, double End, double Import, double Export)[] blocks =
        [
            (0, 2, Day, DayExport), (2, 5, Night, NightExport), (5, 16, Day, DayExport), (16, 19, Peak, PeakExport), (19, 24, Day, DayExport),
        ];
        for (int d = firstDay; d <= lastDay; d++)
        {
            foreach ((double s, double e, double import, double exp) in blocks)
            {
                DateTime start = Utc(d, s);
                DateTime end = Utc(d, e);
                if (start >= until)
                {
                    continue;
                }

                rates.Add(new EnergyRate { StartTimeUtc = start, EndTimeUtc = end > until ? until : end, RateIncVat = export ? exp : import });
            }
        }

        return rates;
    }

    private static BatteryControlService Controller(List<EnergyRate> import, List<EnergyRate> export)
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IScheduler>());
        services.AddSingleton(Substitute.For<IHomeBattery>());
        services.AddSingleton(Substitute.For<ICarCharger>());
        services.AddSingleton(Substitute.For<IElectricityMeter>());
        services.AddSingleton(Substitute.For<ILogger<BatteryControlService>>());
        services.AddSingleton(Substitute.For<IBatteryRulesPersistenceService>());
        services.AddSingleton(Substitute.For<IElectricityRatesReader>());
        services.AddSingleton(Substitute.For<IDeviceSettingsPersistenceService>());
        services.AddSingleton(Substitute.For<IGracefulShutdownService>());
        services.AddSingleton(Substitute.For<IVppEventSource>());
        services.AddSingleton(Substitute.For<IBatteryDecisionApiClient>());
        services.AddSingleton(Substitute.For<IAutoPlanService>());
        services.AddSingleton(new WebSynchronisationConfiguration());
        services.AddSingleton<FakeTimeProvider>();
        services.AddSingleton<TimeProvider>(provider => provider.GetRequiredService<FakeTimeProvider>());
        services.AddSingleton<BatteryControlService>();
        ServiceProvider provider = services.BuildServiceProvider();

        BatteryControlService sut = provider.GetRequiredService<BatteryControlService>();
        sut.MarkAsInitialized();
        provider.GetRequiredService<FakeTimeProvider>().SetSpecificDateTime(SevenAm);

        IElectricityRatesReader rates = provider.GetRequiredService<IElectricityRatesReader>();
        // Like the real reader: the records that overlap the window asked for.
        rates.GetElectricityImportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(call =>
            import.Where(r => r.StartTimeUtc < call.ArgAt<DateTime>(1) && r.EndTimeUtc > call.ArgAt<DateTime>(0)).ToList());
        rates.GetElectricityExportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(call =>
            export.Where(r => r.StartTimeUtc < call.ArgAt<DateTime>(1) && r.EndTimeUtc > call.ArgAt<DateTime>(0)).ToList());
        return sut;
    }

    /// <summary>Kevin's rates on the morning of 3 December: yesterday and today whole, tomorrow only to 02:00.</summary>
    private static async Task<BatteryControlService> KevinsController()
    {
        DateTime until = Utc(4, 2);
        BatteryControlService sut = Controller(Flux(2, 4, until, export: false), Flux(2, 4, until, export: true));
        await sut.RefreshRatesAsync();
        return sut;
    }

    private static (double Import, double Export) At(BatteryControlService sut, int day, double hour)
    {
        (IReadOnlyList<PricePoint> prices, IReadOnlyList<PricePoint>? published) = sut.BuildPlanningPrices();
        return AutoPlanService.PriceAt([.. prices.OrderBy(p => p.At)], new DateTimeOffset(Utc(day, hour), TimeSpan.Zero), TimeZoneInfo.Utc,
            published == null ? null : [.. published.OrderBy(p => p.At)]);
    }

    [TestMethod]
    public async Task WhenOnlyTheStartOfTomorrowIsPublished_TheRestRepeatsTodaysPattern_NotTheLastRate()
    {
        BatteryControlService sut = await KevinsController();

        // What Octopus has published stands: 00:00 to 02:00 tomorrow is the day rate.
        At(sut, 4, 1).Import.ShouldBe(Day, 0.001);
        // Past 02:00 tomorrow nothing is published, so it is today's pattern at the same time, not the day rate held on.
        At(sut, 4, 3).Import.ShouldBe(Night, 0.001);
        At(sut, 4, 3).Export.ShouldBe(NightExport, 0.001);
        At(sut, 4, 6).Import.ShouldBe(Day, 0.001);
        At(sut, 4, 17).Import.ShouldBe(Peak, 0.001);
        At(sut, 4, 17).Export.ShouldBe(PeakExport, 0.001);
        At(sut, 4, 20).Import.ShouldBe(Day, 0.001);
    }

    [TestMethod]
    public async Task TheDaysAfterTomorrow_RepeatTheWholePattern_NotAFlatDay()
    {
        BatteryControlService sut = await KevinsController();

        foreach (int day in new[] { 5, 6, 9, 10 })
        {
            At(sut, day, 3).Import.ShouldBe(Night, 0.001, $"{day} December, 03:00");
            At(sut, day, 17).Import.ShouldBe(Peak, 0.001, $"{day} December, 17:00");
            At(sut, day, 17).Export.ShouldBe(PeakExport, 0.001, $"{day} December, 17:00");
        }
    }

    [TestMethod]
    public async Task APlanFromTheMorning_DoesNotBuyAtTheDayRateTonight_WhenTheCheapWindowIsDueAt02()
    {
        BatteryControlService sut = await KevinsController();
        (IReadOnlyList<PricePoint> prices, IReadOnlyList<PricePoint>? published) = sut.BuildPlanningPrices();

        // Kevin's use, an hour at a time (kWh), and no sun.
        double[] use = [0.26, 0.48, 0.21, 0.19, 0.2, 0.16, 0.17, 0.18, 0.18, 0.18, 0.2, 0.2, 0.19, 0.18, 0.17, 0.17, 0.21, 0.21, 0.22, 0.24, 0.22, 0.24, 0.25, 0.28];
        Dictionary<DateOnly, double?[]> pastUse = [];
        Dictionary<DateOnly, double?[]> pastSolar = [];
        for (int d = 1; d <= 14; d++)
        {
            pastUse[DateOnly.FromDateTime(SevenAm.Date).AddDays(-d)] = [.. use.Select(u => (double?)u)];
            pastSolar[DateOnly.FromDateTime(SevenAm.Date).AddDays(-d)] = [.. Enumerable.Repeat((double?)0, 24)];
        }

        AutoPlanRequest request = new(SevenAm, 85, AutoAction.SelfUse, 20, prices, [], _ => new SlotRule.Free(), false, 15, 3680, 5, 8, published);
        List<AutoSlot> slots = AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, AutoPlanService.ProjectionDays, pastSolar, pastUse, NoHours, NoHours, []);
        AutoBattery battery = new(15, 15 * 0.2, 5, 8, 3.68);

        AutoPlan plan = AutoPlanner.Plan(slots, battery, 15 * 0.85, AutoAction.SelfUse, TimeZoneInfo.Utc);

        // Slots that really add charge from the grid (the charge rises), by the rate they buy at.
        List<(PlannedSlot Planned, AutoSlot Slot)> buys =
        [
            .. plan.Slots.Zip(slots, (p, s) => (Planned: p, Slot: s))
                .Where(x => x.Planned.Action == AutoAction.Charge && x.Planned.SocEndKwh > x.Planned.SocStartKwh + 0.01)
        ];

        // Tonight, 19:00 to 02:00 (Kevin's plan charged at 20:00 here), and the same hours on each day after, the plan buys nothing: the
        // 15.5p window follows at 02:00.
        List<string> evening = [.. buys.Where(x => x.Planned.Start.Hour >= 19 || x.Planned.Start.Hour < 2)
            .Select(x => $"{x.Planned.Start:dd HH:mm} at {x.Slot.ImportPence:0.0}p")];
        evening.ShouldBeEmpty("charges between 19:00 and 02:00: " + string.Join(", ", evening));

        // From tomorrow on, nearly all the charge added is bought in the night window (a last point or two of top-up at the day rate
        // after it, to hold the battery full for the peak, is the planner's own and not what this pins), on each day ahead.
        int nights = 0;
        foreach (IGrouping<DateTime, (PlannedSlot Planned, AutoSlot Slot)> day in buys.Where(x => x.Planned.Start >= new DateTimeOffset(Utc(4, 0), TimeSpan.Zero))
                     .GroupBy(x => x.Planned.Start.UtcDateTime.Date).Where(g => g.Key <= new DateTime(2026, 12, 10)))
        {
            double total = day.Sum(x => x.Planned.SocEndKwh - x.Planned.SocStartKwh);
            double atNightRate = day.Where(x => Math.Abs(x.Slot.ImportPence - Night) < 0.01).Sum(x => x.Planned.SocEndKwh - x.Planned.SocStartKwh);
            // 0.85, not 0.9, since 2026-12-17: less is sold at the peak, so less is bought overnight and the same top-up is a bigger share.
            atNightRate.ShouldBeGreaterThan(total * 0.85, $"on {day.Key:yyyy-MM-dd}");
            nights++;
        }

        nights.ShouldBeGreaterThanOrEqualTo(3, "the night window is used on the days ahead");
    }

    [TestMethod]
    public void ARateWithNoEnd_CoversTheDay_AndAWholeDayIsReturnedAsItWas()
    {
        // Intelligent Octopus Go's three blocks, the last open-ended: nothing to complete.
        List<EnergyRate> import =
        [
            new EnergyRate { StartTimeUtc = Utc(4, 0), EndTimeUtc = Utc(4, 5.5), RateIncVat = 7.6 },
            new EnergyRate { StartTimeUtc = Utc(4, 5.5), EndTimeUtc = Utc(4, 23.5), RateIncVat = 35.6 },
            new EnergyRate { StartTimeUtc = Utc(4, 23.5), EndTimeUtc = DateTime.MaxValue, RateIncVat = 7.6 },
        ];
        List<EnergyRate> export = [new EnergyRate { StartTimeUtc = Utc(1, 0), EndTimeUtc = DateTime.MaxValue, RateIncVat = 12 }];
        DateTime date = new(2026, 12, 4);

        PricingSlot.UncoveredFrom(import, export, date).ShouldBe((null, null));

        List<PricingSlot> day = PricingSlot.FromEnergyRatesExact(import, export, date);
        List<PricingSlot> yesterday = [new PricingSlot { TimeMinutes = 0, ImportPrice = 99, ExportPrice = 99 }];
        PricingSlot.CompleteFromPreviousDay(day, yesterday, PricingSlot.UncoveredFrom(import, export, date)).ShouldBeSameAs(day);
    }

    [TestMethod]
    public void WhenOnlyImportStopsShort_OnlyImportIsFilled_AndExportStaysAsPublished()
    {
        List<EnergyRate> import = Flux(4, 4, Utc(4, 2), export: false);
        List<EnergyRate> export = [new EnergyRate { StartTimeUtc = Utc(4, 0), EndTimeUtc = Utc(5, 0), RateIncVat = 7 }];
        DateTime date = new(2026, 12, 4);
        List<PricingSlot> yesterday = PricingSlot.FromEnergyRatesExact(Flux(3, 3, Utc(4, 0), export: false), Flux(3, 3, Utc(4, 0), export: true), new DateTime(2026, 12, 3));

        (int? Import, int? Export) from = PricingSlot.UncoveredFrom(import, export, date);
        from.ShouldBe((120, null));

        List<PricingSlot> slots = PricingSlot.CompleteFromPreviousDay(PricingSlot.FromEnergyRatesExact(import, export, date), yesterday, from);

        slots.Single(s => s.TimeMinutes == 0).ImportPrice.ShouldBe(Day, 0.001);
        slots.Last(s => s.TimeMinutes <= 3 * 60).ImportPrice.ShouldBe(Night, 0.001);
        slots.Last(s => s.TimeMinutes <= 17 * 60).ImportPrice.ShouldBe(Peak, 0.001);
        slots.ShouldAllBe(s => s.ExportPrice == 7, "export was published for the whole day");
    }

    [TestMethod]
    public async Task ThePageIsGivenTheCompletedDay_NotTheLastRateHeldFlat()
    {
        DateTime until = Utc(4, 2);
        List<EnergyRate> import = Flux(2, 4, until, export: false);
        List<EnergyRate> export = Flux(2, 4, until, export: true);
        IElectricityRatesReader rates = Substitute.For<IElectricityRatesReader>();
        rates.GetElectricityImportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(call =>
            import.Where(r => r.StartTimeUtc < call.ArgAt<DateTime>(1) && r.EndTimeUtc > call.ArgAt<DateTime>(0)).ToList());
        rates.GetElectricityExportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(call =>
            export.Where(r => r.StartTimeUtc < call.ArgAt<DateTime>(1) && r.EndTimeUtc > call.ArgAt<DateTime>(0)).ToList());

        List<PricingSlot> pushed = [];
        IBatteryPricingApiClient client = Substitute.For<IBatteryPricingApiClient>();
        client.PostPricingAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Do<List<PricingSlot>>(s => pushed = [.. s])).Returns(Task.CompletedTask);

        FakeTimeProvider time = new();
        time.SetSpecificDateTime(SevenAm);
        ElectricityRatePushService sut = new(
            Substitute.For<IScheduler>(), rates, Substitute.For<IElectricityMeter>(), client,
            new WebSynchronisationConfiguration { HouseId = "test-house" }, null!, Substitute.For<IDeviceSettingsPersistenceService>(),
            time, Microsoft.Extensions.Logging.Abstractions.NullLogger<ElectricityRatePushService>.Instance, Substitute.For<IGracefulShutdownService>(),
            Substitute.For<IEnergyRateHistoryReader>());

        await sut.PushPricingForDateAsync(new DateTime(2026, 12, 4));

        pushed.Last(s => s.TimeMinutes <= 60).ImportPrice.ShouldBe(Day, 0.001);
        pushed.Last(s => s.TimeMinutes <= 3 * 60).ImportPrice.ShouldBe(Night, 0.001);
        pushed.Last(s => s.TimeMinutes <= 17 * 60).ImportPrice.ShouldBe(Peak, 0.001);
        pushed.Last(s => s.TimeMinutes <= 17 * 60).ExportPrice.ShouldBe(PeakExport, 0.001);
    }
}
