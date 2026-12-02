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
/// A live rate override (a smart-charge dispatch at 7.6p on Intelligent Octopus Go) is a one-off, so the daily pattern the planner
/// repeats on days past the published rates must come from the published rates alone. Found by reading the code on 2026-12-02:
/// while tomorrow's rates are unpublished, today is the last known day and the override sits in it.
/// </summary>
[TestClass]
public sealed class RateOverrideRepeatTests
{
    private const double Cheap = 7.6;
    private const double Peak = 35.6;

    private static readonly DateTimeOffset Ten = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();

    /// <summary>Intelligent Octopus Go published for yesterday and today only (tomorrow's rates are not out yet).</summary>
    private static List<EnergyRate> PublishedThroughToday()
    {
        List<EnergyRate> rates = [];
        for (int day = 1; day <= 2; day++)
        {
            DateTime midnight = new(2026, 12, day, 0, 0, 0, DateTimeKind.Utc);
            rates.Add(new EnergyRate { StartTimeUtc = midnight, EndTimeUtc = midnight.AddHours(5.5), RateIncVat = Cheap });
            rates.Add(new EnergyRate { StartTimeUtc = midnight.AddHours(5.5), EndTimeUtc = midnight.AddHours(23.5), RateIncVat = Peak });
            rates.Add(new EnergyRate { StartTimeUtc = midnight.AddHours(23.5), EndTimeUtc = midnight.AddDays(1), RateIncVat = Cheap });
        }

        return rates;
    }

    private static async Task<BatteryControlService> ControllerWithADispatchAtTen()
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
        provider.GetRequiredService<FakeTimeProvider>().SetSpecificDateTime(Ten);

        List<EnergyRate> import = PublishedThroughToday();
        List<EnergyRate> export =
        [
            new EnergyRate { StartTimeUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), EndTimeUtc = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc), RateIncVat = 12 }
        ];
        IElectricityRatesReader rates = provider.GetRequiredService<IElectricityRatesReader>();
        rates.GetElectricityImportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(import);
        rates.GetElectricityExportRatesAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>()).Returns(export);

        await sut.RefreshRatesAsync();

        // 10:00: the live sensor says 7.6p while Octopus published 35.6p: a dispatch.
        await sut.ReactToRateChangeAsync(Cheap / 100);
        return sut;
    }

    private static List<AutoSlot> Slots(BatteryControlService sut)
    {
        (IReadOnlyList<PricePoint> prices, IReadOnlyList<PricePoint>? published) = sut.BuildPlanningPrices();
        AutoPlanRequest request = new(Ten, 50, AutoAction.SelfUse, 20, prices, [], _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8, published);
        return AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, AutoPlanService.ProjectionDays, NoPast, NoPast, NoHours, NoHours, []);
    }

    private static double ImportAt(List<AutoSlot> slots, DateTimeOffset at) => slots.Single(s => s.Start == at).ImportPence;

    [TestMethod]
    public async Task ALiveOverrideOnToday_IsInTodaysSlots_ButNotRepeatedOnTheDaysAfter()
    {
        BatteryControlService sut = await ControllerWithADispatchAtTen();

        List<AutoSlot> slots = Slots(sut);

        ImportAt(slots, new DateTimeOffset(2026, 12, 2, 10, 30, 0, TimeSpan.Zero)).ShouldBe(Cheap, "today still pays the dispatch rate");
        foreach (int day in new[] { 3, 4, 5, 9 })
        {
            ImportAt(slots, new DateTimeOffset(2026, 12, day, 10, 30, 0, TimeSpan.Zero)).ShouldBe(Peak, $"on {day} December, past the published rates");
            ImportAt(slots, new DateTimeOffset(2026, 12, day, 3, 0, 0, TimeSpan.Zero)).ShouldBe(Cheap, $"the overnight window on {day} December is kept");
        }
    }

    [TestMethod]
    public void WhenNothingIsOverridden_TheRepeatIsFromThePricesThemselves()
    {
        List<PricePoint> prices =
        [
            new PricePoint(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), Cheap, 12),
            new PricePoint(new DateTimeOffset(2026, 12, 2, 5, 30, 0, TimeSpan.Zero), Peak, 12),
        ];

        AutoPlanService.PriceAt(prices, new DateTimeOffset(2026, 12, 6, 10, 45, 0, TimeSpan.Zero), TimeZoneInfo.Utc, null).Import.ShouldBe(Peak);
    }

    [TestMethod]
    public void ThePublishedRates_NotTheOverridden_AreWhatAFutureDayRepeats_AndTodayKeepsTheOverride()
    {
        List<PricePoint> published =
        [
            new PricePoint(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), Cheap, 12),
            new PricePoint(new DateTimeOffset(2026, 12, 2, 5, 30, 0, TimeSpan.Zero), Peak, 12),
        ];
        List<PricePoint> overridden =
        [
            published[0],
            published[1],
            new PricePoint(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero), Cheap, 12),
            new PricePoint(new DateTimeOffset(2026, 12, 2, 10, 30, 0, TimeSpan.Zero), Peak, 12),
        ];

        AutoPlanService.PriceAt(overridden, new DateTimeOffset(2026, 12, 2, 10, 15, 0, TimeSpan.Zero), TimeZoneInfo.Utc, published).Import.ShouldBe(Cheap);
        AutoPlanService.PriceAt(overridden, new DateTimeOffset(2026, 12, 7, 10, 15, 0, TimeSpan.Zero), TimeZoneInfo.Utc, published).Import.ShouldBe(Peak);
    }
}
