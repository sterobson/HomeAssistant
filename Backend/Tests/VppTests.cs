using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;

namespace HomeAssistant.Tests;

/// <summary>Axle Energy VPP events: reading Axle, keeping the events, planning the battery, and pricing past hours.</summary>
[TestClass]
public sealed class VppTests
{
    // The house's battery on 2026-12-01: 20.4 kWh, 3.68 kW export limit, 20% self-use floor.
    private static readonly VppBatteryFacts Facts = new(20.4, 3680, 20, 1.0, 5.0);

    private static readonly DateTimeOffset Today = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset At(int hour, int minute = 0, int day = 0) => Today.AddDays(day).AddHours(hour).AddMinutes(minute);

    private static VppEvent ExportEvent(DateTimeOffset start, double hours = 1, bool optedOut = false) =>
        new(start, start.AddHours(hours), VppEventDirection.Export, optedOut);

    /// <summary>Intelligent Octopus Go in winter (GMT): 7p from 23:30 to 05:30, 25p otherwise, export 12p.</summary>
    private static List<PricePoint> IogPrices()
    {
        List<PricePoint> prices = [];
        for (int day = -1; day <= 2; day++)
        {
            prices.Add(new PricePoint(At(5, 30, day), 25, 12));
            prices.Add(new PricePoint(At(23, 30, day), 7, 12));
        }

        return prices;
    }

    // ===== Planner =====

    [TestMethod]
    public void RequiredAtStart_IsTheFloorPlusAnHourAtTheExportLimitAndHouseLoad()
    {
        double required = VppEventPlanner.RequiredAtStartPercent(ExportEvent(At(17)), Facts);

        // (3.68 + 1.0) kWh / 0.95 = 4.93 kWh, plus the 0.5 kWh margin (5% would be 0.25), = 5.43 kWh = 26.6% of 20.4 kWh, on top of 20%.
        required.ShouldBe(46.6, 0.1);
    }

    [TestMethod]
    public void DuringAnExportEvent_ItDischargesToTheFloor()
    {
        VppPlan plan = VppEventPlanner.Plan(At(17, 20), ExportEvent(At(17)), 80, IogPrices(), Facts);

        plan.Action.ShouldBe(VppPlanAction.Discharge);
        plan.TargetPercent.ShouldBe(20);
    }

    [TestMethod]
    public void AnOptedOutOrImportEvent_ChangesNothing()
    {
        VppEventPlanner.Plan(At(17, 20), ExportEvent(At(17), optedOut: true), 80, IogPrices(), Facts).Action.ShouldBe(VppPlanAction.None);
        VppEvent import = new(At(17), At(18), VppEventDirection.Import, false);
        VppEventPlanner.Plan(At(17, 20), import, 80, IogPrices(), Facts).Action.ShouldBe(VppPlanAction.None);
    }

    [TestMethod]
    public void AnEventBeyondTheHorizon_ChangesNothingYet()
    {
        VppEventPlanner.Plan(At(12), ExportEvent(At(17, day: 3)), 50, IogPrices(), Facts).Action.ShouldBe(VppPlanAction.None);
    }

    [TestMethod]
    public void AnEventTomorrow_DoesNotHoldBackTonightsExport_BecauseTheCheapWindowRefillsTheBattery()
    {
        // 18:00 today, event 17:00 tomorrow: the overnight 7p window can charge far more than the event needs.
        VppPlan plan = VppEventPlanner.Plan(At(18), ExportEvent(At(17, day: 1)), 60, IogPrices(), Facts);

        plan.Action.ShouldBe(VppPlanAction.Reserve);
        plan.ReservePercent.ShouldBe(20, 0.01);
    }

    [TestMethod]
    public void DuringTheCheapWindowBeforeAMorningEvent_ItChargesEnoughToCoverTheEvent()
    {
        // 04:00, cheap until 05:30, event 06:00-07:00: needs 46.6% plus half an hour of house load (2.5%) by 05:30.
        VppPlan plan = VppEventPlanner.Plan(At(4), ExportEvent(At(6)), 40, IogPrices(), Facts);

        plan.Action.ShouldBe(VppPlanAction.Charge);
        plan.TargetPercent.ShouldBe(49.1, 0.1);
    }

    [TestMethod]
    public void DuringTheCheapWindow_WithEnoughAlready_ItDoesNotCharge()
    {
        VppPlan plan = VppEventPlanner.Plan(At(4), ExportEvent(At(6)), 60, IogPrices(), Facts);

        plan.Action.ShouldBe(VppPlanAction.Reserve);
    }

    [TestMethod]
    public void AfterTheCheapWindow_ItKeepsWhatTheEventAndTheHouseWillNeed()
    {
        // 14:00, event 17:00: 46.6% at the start plus 3 h of house load (14.7%).
        VppPlan plan = VppEventPlanner.Plan(At(14), ExportEvent(At(17)), 85, IogPrices(), Facts);

        plan.Action.ShouldBe(VppPlanAction.Reserve);
        plan.ReservePercent.ShouldBe(61.3, 0.1);
    }

    [TestMethod]
    public void ShortWithNoCheapSlotLeft_ItHoldsRatherThanChargesWhileThereIsStillTime()
    {
        // 16:00, event 17:00, 40%: short of the 46.6% the event needs, but the latest start (45 minutes of charging at 25% longer than the rate says: 32.6%) is still behind us.
        VppPlan plan = VppEventPlanner.Plan(At(16), ExportEvent(At(17)), 40, IogPrices(), Facts);

        plan.Action.ShouldBe(VppPlanAction.Hold);
        plan.HoldPercent.ShouldBe(46.6, 0.1);
    }

    [TestMethod]
    public void ShortWithNoCheapSlotLeft_ItChargesOnlyOnceItCanWaitNoLonger()
    {
        // 16:30, event 17:00, 30%: only 15 minutes of the half hour count (the lead), at 25% longer, so the line is 46.6% − 4.7% = 41.9%; below it, it charges, to the 46.6% itself.
        VppPlan plan = VppEventPlanner.Plan(At(16, 30), ExportEvent(At(17)), 30, IogPrices(), Facts);

        plan.Action.ShouldBe(VppPlanAction.Charge);
        plan.TargetPercent.ShouldBe(46.6, 0.1);
        plan.JustInTime.ShouldBeTrue();
    }

    [TestMethod]
    public void AtThePeakRate_ItBuysNothingUntilTheLatestTimeThatStillReachesTheEventsLevel()
    {
        // 15:30, event 17:00. The charge must be done 15 minutes before the start, at 25% longer than the rate says: the 75 minutes
        // left count as 60 at 4.75 kWh an hour = 4.75 kWh = 23.3%, so the latest start is below 46.6% - 23.3% = 23.3%.
        VppPlan above = VppEventPlanner.Plan(At(15, 30), ExportEvent(At(17)), 35, IogPrices(), Facts);
        above.Action.ShouldBe(VppPlanAction.Hold);

        VppPlan below = VppEventPlanner.Plan(At(15, 30), ExportEvent(At(17)), 22, IogPrices(), Facts);
        below.Action.ShouldBe(VppPlanAction.Charge);
        below.JustInTime.ShouldBeTrue();
        below.TargetPercent.ShouldBe(46.6, 0.1);
    }

    [TestMethod]
    public void OnceAJustInTimeChargeHasStarted_ItCarriesOnToTheEventsLevel_NotJustToTheLine()
    {
        // The line is passed a few minutes into the charge; stopping there would switch the inverter every few minutes.
        VppPlan carrying = VppEventPlanner.Plan(At(16, 10), ExportEvent(At(17)), 30, IogPrices(), Facts, continuingJustInTimeCharge: true);
        carrying.Action.ShouldBe(VppPlanAction.Charge);
        carrying.TargetPercent.ShouldBe(46.6, 0.1);

        // Not asked to carry on, and above the line (32.6% at 16:10... 33.7%): holds instead.
        VppEventPlanner.Plan(At(16, 10), ExportEvent(At(17)), 38, IogPrices(), Facts).Action.ShouldBe(VppPlanAction.Hold);
    }

    [TestMethod]
    public void TheChargeSlowsDownAboveTheTaperKnee()
    {
        // To a full battery (20.4 kWh) in an hour: 0.6 h in the 2.5 kW taper above 93% (18.97 kWh), the other 0.4 h at 5 kW.
        double from = VppEventPlanner.ChargedFrom(20.4, 1, Facts);

        from.ShouldBe(18.972 - (4.75 * 0.4), 0.05);

        // Below the knee it is the full rate.
        VppEventPlanner.ChargedFrom(15, 1, Facts).ShouldBe(15 - 4.75, 0.001);
    }

    [TestMethod]
    public void AForecastWithTheSunAboveTheHouse_NeedsLessHeldThanAFlatKilowatt()
    {
        // 12:00-17:00: the house uses 1 kWh an hour and the sun gives 3, so nothing needs holding for the house's draw, and the
        // event itself (17:00-18:00, the sun above the house throughout) is the export limit alone.
        List<VppForecastSlot> sunny = Enumerable.Range(12, 6)
            .Select(h => new VppForecastSlot(At(h), At(h + 1), 3, 1)).ToList();
        VppBatteryFacts withSun = Facts with { Forecast = sunny };

        // (3.68 / 0.95) = 3.87 kWh + the 0.5 kWh margin = 4.37 kWh = 21.4% on top of the floor.
        VppEventPlanner.RequiredAtStartPercent(ExportEvent(At(17)), withSun).ShouldBe(41.4, 0.1);

        VppPlan plan = VppEventPlanner.Plan(At(14), ExportEvent(At(17)), 85, IogPrices(), withSun);
        plan.ReservePercent.ShouldBeLessThan(VppEventPlanner.Plan(At(14), ExportEvent(At(17)), 85, IogPrices(), Facts).ReservePercent);
        plan.ReservePercent.ShouldBe(20, 0.1);
    }

    [TestMethod]
    public void AForecastWithAHeavierHouseThanAKilowatt_HoldsMore()
    {
        // 2 kWh an hour and no sun from 12:00: the three hours before the event draw 6 kWh (29.4%), not 3 kWh.
        List<VppForecastSlot> heavy = Enumerable.Range(12, 6)
            .Select(h => new VppForecastSlot(At(h), At(h + 1), 0, 2)).ToList();
        VppBatteryFacts withHeavyHouse = Facts with { Forecast = heavy };

        // Event: (3.68 + 2.0) / 0.95 = 5.98 kWh + 0.5 margin = 6.48 kWh = 31.8%, so 51.8% at the start.
        VppEventPlanner.RequiredAtStartPercent(ExportEvent(At(17)), withHeavyHouse).ShouldBe(51.8, 0.1);

        VppPlan plan = VppEventPlanner.Plan(At(14), ExportEvent(At(17)), 90, IogPrices(), withHeavyHouse);
        plan.ReservePercent.ShouldBe(51.8 + 29.4, 0.2);
    }

    [TestMethod]
    public void AStretchTheForecastDoesNotCover_UsesTheFixedHouseLoad()
    {
        List<VppForecastSlot> onlyTheEvent = [new VppForecastSlot(At(17), At(18), 0, 2)];
        VppBatteryFacts partial = Facts with { Forecast = onlyTheEvent };

        // Before 17:00 the 1 kW stands; in the event the forecast's 2 kWh does.
        VppEventPlanner.HouseDrawKwh(partial, At(14), At(17), allowSurplus: true).ShouldBe(3, 0.001);
        VppEventPlanner.HouseDrawKwh(partial, At(17), At(18), allowSurplus: true).ShouldBe(2, 0.001);
    }

    [TestMethod]
    public void OnTheMorningOfAnEvent_AFullBatteryIsNotStopped_ItOnlyKeepsTheZonesFromExportingTooMuch()
    {
        // 05:40, event 17:00, 99%: the reserve with 11 h of house draw is ~100%, but the event itself needs 46.6%.
        // Stopping here would import all day at the peak rate to protect energy the event cannot use.
        VppPlan plan = VppEventPlanner.Plan(At(5, 40), ExportEvent(At(17)), 99, IogPrices(), Facts);

        plan.Action.ShouldBe(VppPlanAction.Reserve);
        plan.HoldPercent.ShouldBe(46.6, 0.1);
    }

    [TestMethod]
    public void WithNoPricesKnown_TheRunUpIsNotStopped()
    {
        VppPlan plan = VppEventPlanner.Plan(At(18), ExportEvent(At(17, day: 1)), 85, [], Facts);

        plan.Action.ShouldBe(VppPlanAction.Reserve);
    }

    [TestMethod]
    public void NoEvent_ChangesNothing()
    {
        VppEventPlanner.Plan(At(14), null, 50, IogPrices(), Facts).Action.ShouldBe(VppPlanAction.None);
    }

    // ===== Reading Axle =====

    [TestMethod]
    public void Parse_ReadsAnExportEvent()
    {
        AxlePollResult result = AxleClient.Parse(
            """{"start_time":"2026-12-02T17:00:00+00:00","end_time":"2026-12-02T18:00:00Z","import_export":"export","updated_at":"2026-12-01T10:00:00Z","opted_out":false}""");

        result.Succeeded.ShouldBeTrue();
        result.Event.ShouldNotBeNull();
        result.Event.Start.ShouldBe(At(17));
        result.Event.End.ShouldBe(At(18));
        result.Event.Direction.ShouldBe(VppEventDirection.Export);
        result.Event.OptedOut.ShouldBeFalse();
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("""{"start_time":null,"end_time":null,"import_export":null}""")]
    [DataRow("")]
    public void Parse_TreatsEmptyAnswersAsNoEvent(string body)
    {
        AxlePollResult result = AxleClient.Parse(body);

        result.Succeeded.ShouldBeTrue();
        result.Event.ShouldBeNull();
    }

    [TestMethod]
    public void Parse_ReadsOptedOutAndImport()
    {
        AxlePollResult result = AxleClient.Parse(
            """{"start_time":"2026-12-02T17:00:00Z","end_time":"2026-12-02T18:00:00Z","import_export":"import","updated_at":"2026-12-01T10:00:00Z","opted_out":true}""");

        result.Event!.Direction.ShouldBe(VppEventDirection.Import);
        result.Event.OptedOut.ShouldBeTrue();
    }

    [TestMethod]
    [DataRow("""{"start_time":"2026-12-02T17:00:00Z","end_time":"2026-12-02T18:00:00Z","import_export":"sideways"}""")]
    [DataRow("""{"start_time":"2026-12-02T18:00:00Z","end_time":"2026-12-02T17:00:00Z","import_export":"export"}""")]
    [DataRow("""{"start_time":"2026-12-02T17:00:00","end_time":"2026-12-02T18:00:00","import_export":"export"}""")]
    [DataRow("""{"start_time":"2026-12-02T17:00:00Z","end_time":"2026-12-02T18:00:00Z","import_export":"export","opted_out":"no"}""")]
    [DataRow("not json")]
    public void Parse_FailsRatherThanGuesses(string body)
    {
        AxleClient.Parse(body).Succeeded.ShouldBeFalse();
    }

    // ===== Keeping events =====

    [TestMethod]
    public void ApplyPoll_AddsANewEventOnce()
    {
        List<VppEventDto> events = [];

        VppEventService.ApplyPoll(events, At(9), ExportEvent(At(17)), null).Count.ShouldBe(1);
        VppEventService.ApplyPoll(events, At(9, 10), ExportEvent(At(17)), null).Count.ShouldBe(0);

        events.Count.ShouldBe(1);
        events[0].Direction.ShouldBe("export");
        events[0].Cancelled.ShouldBeFalse();
    }

    [TestMethod]
    public void ApplyPoll_CancelsAFutureEventAxleNoLongerShows_ButKeepsOneThatHasStarted()
    {
        List<VppEventDto> events = [];
        VppEventService.ApplyPoll(events, At(9), ExportEvent(At(17)), null);

        // Running: Axle may stop showing it at its end; it is not cancelled.
        VppEventService.ApplyPoll(events, At(17, 30), null, null).Count.ShouldBe(0);
        events[0].Cancelled.ShouldBeFalse();

        VppEventService.ApplyPoll(events, At(9), ExportEvent(At(19)), null);
        List<VppEventDto> changed = VppEventService.ApplyPoll(events, At(10), null, null);

        changed.Count.ShouldBe(1);
        changed[0].Cancelled.ShouldBeTrue();
    }

    [TestMethod]
    public void ApplyPoll_AMovedEventCancelsTheOldTimeAndAddsTheNew_AndShowingItAgainRestoresIt()
    {
        List<VppEventDto> events = [];
        VppEventService.ApplyPoll(events, At(9), ExportEvent(At(18)), null);

        VppEventService.ApplyPoll(events, At(10), ExportEvent(At(17)), null);
        events.Count.ShouldBe(2);
        // 18:00 is later than the event shown, so it may simply be the next one: kept.
        events.ShouldAllBe(e => !e.Cancelled);

        VppEventService.ApplyPoll(events, At(10, 10), ExportEvent(At(19)), null);
        events.Count(e => e.Cancelled).ShouldBe(2);

        VppEventService.ApplyPoll(events, At(10, 20), ExportEvent(At(17)), null);
        events.Single(e => VppEventService.TryToEvent(e, out VppEvent? parsed) && parsed!.Start == At(17)).Cancelled.ShouldBeFalse();
    }

    // ===== Tokens: none, invalid, and set from the website =====

    private static AxleTokenDto EncryptFor(string publicKey, string token, string setAt)
    {
        using System.Security.Cryptography.RSA rsa = System.Security.Cryptography.RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        byte[] cipher = rsa.Encrypt(System.Text.Encoding.UTF8.GetBytes(token), System.Security.Cryptography.RSAEncryptionPadding.OaepSHA256);
        return new AxleTokenDto { EncryptedToken = Convert.ToBase64String(cipher), SetAt = setAt };
    }

    [TestMethod]
    public void TokenStore_ATokenFromTheWebsite_IsDecryptedUsedAndKeptAcrossRestarts_AndRemovingItFallsBackToTheConfigFile()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"axle-test-{Guid.NewGuid():N}.json");
        try
        {
            AxleConfiguration config = new() { Token = "from-config" };
            AxleTokenStore store = new(config, Substitute.For<ILogger<AxleTokenStore>>(), path);
            store.Source.ShouldBe("settings");
            store.Token.ShouldBe("from-config");

            store.Apply(EncryptFor(store.PublicKey, "from-web", "2026-12-01T10:00:00Z"), out string? error).ShouldBeTrue();
            error.ShouldBeNull();
            store.Token.ShouldBe("from-web");
            store.Source.ShouldBe("web");

            AxleTokenStore restarted = new(config, Substitute.For<ILogger<AxleTokenStore>>(), path);
            restarted.PublicKey.ShouldBe(store.PublicKey);
            restarted.Token.ShouldBe("from-web");
            restarted.AppliedSetAt.ShouldBe("2026-12-01T10:00:00Z");

            restarted.Apply(new AxleTokenDto { EncryptedToken = string.Empty, SetAt = "2026-12-01T11:00:00Z" }, out _).ShouldBeTrue();
            restarted.Token.ShouldBe("from-config");
            restarted.Source.ShouldBe("settings");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [TestMethod]
    public void TokenStore_ATokenItCannotDecrypt_IsReportedAndTheOldTokenKept()
    {
        AxleTokenStore store = new(new AxleConfiguration(), Substitute.For<ILogger<AxleTokenStore>>(), null);
        store.Source.ShouldBe("none");
        store.Token.ShouldBeNull();
        store.Apply(EncryptFor(store.PublicKey, "good", "2026-12-01T10:00:00Z"), out _);

        AxleTokenStore other = new(new AxleConfiguration(), Substitute.For<ILogger<AxleTokenStore>>(), null);
        store.Apply(EncryptFor(other.PublicKey, "for-another-key", "2026-12-01T11:00:00Z"), out string? error).ShouldBeFalse();

        error.ShouldNotBeNull();
        store.Token.ShouldBe("good");
        store.AppliedSetAt.ShouldBe("2026-12-01T11:00:00Z");
    }

    private static (VppEventService Service, IAxleClient Axle, IVppEventApiClient Api) CreateEventService(DateTimeOffset now, bool hasToken)
    {
        IAxleClient axle = Substitute.For<IAxleClient>();
        axle.IsConfigured.Returns(hasToken);
        IAxleTokenProvider tokens = Substitute.For<IAxleTokenProvider>();
        tokens.Source.Returns(hasToken ? "settings" : "none");
        tokens.PublicKey.Returns("key");
        IVppEventApiClient api = Substitute.For<IVppEventApiClient>();
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(now);
        VppEventService service = new(axle, tokens, null, api, new WebSynchronisationConfiguration { HouseId = "TEST" },
            Substitute.For<IScheduler>(), time, Substitute.For<ILogger<VppEventService>>(), Substitute.For<IGracefulShutdownService>(), null);
        return (service, axle, api);
    }

    [TestMethod]
    public async Task WithNoToken_AxleIsNotCalled_NoEventIsKnown_AndTheStatusSaysSo()
    {
        (VppEventService service, IAxleClient axle, IVppEventApiClient api) = CreateEventService(At(9), hasToken: false);

        await service.PollAsync();

        await axle.DidNotReceive().GetEventAsync(Arg.Any<System.Threading.CancellationToken>());
        service.NextEvent(At(9)).ShouldBeNull();
        await api.Received(1).PostStatusAsync("TEST", Arg.Is<AxleStatusDto>(s => s.TokenSource == "none" && s.LastPollOk == null && s.PublicKey == "key"));
    }

    [TestMethod]
    public async Task WithAnInvalidToken_KnownEventsAreKept_AndTheErrorIsReported()
    {
        (VppEventService service, IAxleClient axle, IVppEventApiClient api) = CreateEventService(At(9), hasToken: true);
        axle.GetEventAsync(Arg.Any<System.Threading.CancellationToken>()).Returns(new AxlePollResult(true, ExportEvent(At(17)), null, null));
        await service.PollAsync();

        axle.GetEventAsync(Arg.Any<System.Threading.CancellationToken>()).Returns(AxlePollResult.Failed("Axle refused the token (401)"));
        await service.PollAsync();

        service.NextEvent(At(9)).ShouldNotBeNull();
        await api.Received().PostStatusAsync("TEST", Arg.Is<AxleStatusDto>(s => s.LastPollOk == false && s.LastError == "Axle refused the token (401)"));
    }

    // ===== Earnings =====

    [TestMethod]
    public void VppNetExport_CountsOnlyThePartOfTheHourInsideTheEvent_NetOfImport()
    {
        List<NumericHistoryEntry> export = [new() { LastChanged = At(16).UtcDateTime, State = 3600 }];
        List<NumericHistoryEntry> import = [new() { LastChanged = At(16).UtcDateTime, State = 600 }];
        List<VppEvent> events = [ExportEvent(At(17, 30))];

        double kwh = EnergyHistoryPushService.VppNetExportKwh(export, import, events, At(17).UtcDateTime, At(18).UtcDateTime);

        // Half an hour at 3.6 kW out and 0.6 kW in.
        kwh.ShouldBe(1.5, 0.001);
    }

    [TestMethod]
    public void VppNetExport_IgnoresOptedOutAndImportEvents()
    {
        List<NumericHistoryEntry> export = [new() { LastChanged = At(16).UtcDateTime, State = 3600 }];
        List<VppEvent> events =
        [
            ExportEvent(At(17), optedOut: true),
            new(At(17), At(18), VppEventDirection.Import, false)
        ];

        EnergyHistoryPushService.VppNetExportKwh(export, [], events, At(17).UtcDateTime, At(18).UtcDateTime).ShouldBe(0);
    }

    // ===== The battery controller =====

    [TestMethod]
    [DataRow(false, DisplayName = "Car not charging")]
    [DataRow(true, DisplayName = "Car charging")]
    public async Task DuringAnExportEvent_TheBatteryDischargesWhateverTheZonesSay(bool isCarCharging)
    {
        (BatteryControlService sut, IHomeBattery battery, _) = CreateController(At(17, 10), ExportEvent(At(17)), 80, BatteryState.NormalTOU, isCarCharging);

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task DuringAnExportEvent_AtTheFloor_ItStopsDischarging()
    {
        (BatteryControlService sut, IHomeBattery battery, _) = CreateController(At(17, 50), ExportEvent(At(17)), 20, BatteryState.ForceDischarging, false);

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task BeforeAnEvent_AnExportZoneStopsAtTheReserveInsteadOfItsTarget_AndTheHouseCarriesOnFromTheBattery()
    {
        // 14:00, event 17:00: reserve 58.8%. The zone would export to 30%; at 58.5% it stops exporting, but the
        // battery still feeds the house, since the event itself needs only 44.1%.
        (BatteryControlService sut, IHomeBattery battery, _) = CreateController(At(14), ExportEvent(At(17)), 70, BatteryState.ForceDischarging, false);
        sut.SetCurrentRules(ExportZone(30));

        await sut.SetBatteryState("unit test");
        battery.DidNotReceive().SetHomeBatteryState(Arg.Any<BatteryState>());

        battery.CurrentChargePercent.Returns(58.5);
        await sut.SetBatteryState("unit test");
        battery.Received(1).SetHomeBatteryState(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task BeforeAnEvent_DownToWhatTheEventNeeds_TheBatteryIsStoppedAndStaysStopped()
    {
        (BatteryControlService sut, IHomeBattery battery, _) = CreateController(At(14), ExportEvent(At(17)), 44, BatteryState.NormalTOU, false);
        sut.SetCurrentRules(ExportZone(30));

        await sut.SetBatteryState("unit test");
        battery.Received(1).SetHomeBatteryState(BatteryState.Stopped);

        // Stopped now; the figure shrinks a little as the event nears, but it does not go back to self-use.
        battery.ClearReceivedCalls();
        battery.GetHomeBatteryState().Returns(BatteryState.Stopped);
        battery.CurrentChargePercent.Returns(44.5);
        await sut.SetBatteryState("unit test");
        battery.DidNotReceive().SetHomeBatteryState(Arg.Any<BatteryState>());
    }

    [TestMethod]
    public async Task WithoutAnEvent_TheExportZoneRunsToItsTarget()
    {
        (BatteryControlService sut, IHomeBattery battery, _) = CreateController(At(14), null, 40, BatteryState.ForceDischarging, false);
        sut.SetCurrentRules(ExportZone(30));

        await sut.SetBatteryState("unit test");

        battery.DidNotReceive().SetHomeBatteryState(Arg.Any<BatteryState>());
    }

    private static BatteryZoneRules ExportZone(int targetPercent) => new()
    {
        Rules =
        [
            new BatteryZoneRule
            {
                Id = "export",
                StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 0 },
                EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 1440 },
                Action = BatteryZoneAction.Export,
                TargetPercent = targetPercent
            }
        ]
    };

    [TestMethod]
    public async Task ADischargeForAnEvent_IsRecordedAsTheVpps_WithItsReason()
    {
        (BatteryControlService sut, _, IBatteryDecisionApiClient decisions) = CreateController(At(17, 10), ExportEvent(At(17)), 80, BatteryState.NormalTOU, false);

        await sut.SetBatteryState("unit test");

        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d.Count == 1 && d[0].State == "ForceDischarging" && d[0].Cause == "vpp"
            && d[0].Reason.Contains("VPP export event until 18:00") && d[0].VppEventStart != null));
    }

    [TestMethod]
    public async Task AnExportZoneHeldBackForAnEvent_IsRecordedAsTheVpps()
    {
        (BatteryControlService sut, IHomeBattery battery, IBatteryDecisionApiClient decisions) = CreateController(At(14), ExportEvent(At(17)), 58.5, BatteryState.ForceDischarging, false);
        sut.SetCurrentRules(ExportZone(30));

        await sut.SetBatteryState("unit test");

        battery.Received(1).SetHomeBatteryState(BatteryState.NormalTOU);
        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d => d[0].Cause == "vpp" && d[0].Reason.StartsWith("Not exporting below")));
    }

    [TestMethod]
    public async Task WithoutAnEvent_AZoneDecisionIsRecordedAsTheZones()
    {
        (BatteryControlService sut, _, IBatteryDecisionApiClient decisions) = CreateController(At(14), null, 60, BatteryState.NormalTOU, false);
        sut.SetCurrentRules(ExportZone(30));

        await sut.SetBatteryState("unit test");

        await decisions.Received(1).PostDecisionsAsync("TEST", Arg.Is<List<BatteryDecisionDto>>(d =>
            d[0].State == "ForceDischarging" && d[0].Cause == "zone" && d[0].Reason.StartsWith("Battery rule: export to 30%")));
    }

    [TestMethod]
    public async Task BeforeAnEvent_ThePlanIsPublishedUpToItsStart()
    {
        (BatteryControlService sut, _, IBatteryDecisionApiClient decisions) = CreateController(At(14), ExportEvent(At(17)), 80, BatteryState.NormalTOU, false);

        await sut.SetBatteryState("unit test");

        await decisions.Received(1).PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p =>
            p.Event != null && p.Points.Count == 13 && p.Points[0].ReservePercent > p.Points[12].ReservePercent
            && Math.Abs(p.Points[12].HoldPercent - 46.6) < 0.1));
    }

    [TestMethod]
    public void TheForecast_HoldsWhatTheEventNeeds_AndTheReserveAddsTheHousesDraw()
    {
        List<VppForecastPoint> points =
            VppEventPlanner.Forecast(At(14), ExportEvent(At(17)), IogPrices(), Facts, TimeSpan.FromHours(1));

        points.Count.ShouldBe(4);
        points[0].ReservePercent.ShouldBe(61.3, 0.1);
        points[0].HoldPercent.ShouldBe(46.6, 0.1);
        points[3].At.ShouldBe(At(17));
        points.ShouldAllBe(p => !p.ReserveCapped);
    }

    // Kevin's house (2026-12-02): a 15 kWh battery, about 7 kWh deliverable into a 19:30 event, a 20% floor, and Flux-like
    // prices whose import is never below the export price, so nothing is ever "cheap" to charge for the run-up.
    private static readonly VppBatteryFacts KevinFacts = new(15, 5600, 20, 1.0, 5.0);

    private static List<PricePoint> FluxPrices()
    {
        List<PricePoint> prices = [];
        for (int day = -1; day <= 2; day++)
        {
            prices.Add(new PricePoint(At(2, 0, day), 17, 8));
            prices.Add(new PricePoint(At(5, 0, day), 29, 15));
            prices.Add(new PricePoint(At(16, 0, day), 41, 30));
            prices.Add(new PricePoint(At(19, 0, day), 29, 15));
        }

        return prices;
    }

    [TestMethod]
    public void KevinsReserve_IsFlatAt100WhileTheHouseDrawPlusTheEventDoesNotFit_AndSaysSo()
    {
        VppEvent vppEvent = ExportEvent(At(19, 30));

        List<VppForecastPoint> points = VppEventPlanner.Forecast(At(7), vppEvent, FluxPrices(), KevinFacts, TimeSpan.FromMinutes(15));

        // The event needs (5.6 + 1.0) / 0.95 = 6.95 kWh above the 20% floor, plus the 5% margin: 69.6% at its start. Every hour before it adds a
        // kWh of house draw, which passes the 15 kWh battery about four and a half hours out.
        VppEventPlanner.RequiredAtStartPercent(vppEvent, KevinFacts).ShouldBe(69.6, 0.1);
        points.Where(p => p.At < At(14, 59)).ShouldAllBe(p => p.ReserveCapped && p.ReservePercent == 100);
        points.Where(p => p.At >= At(15, 0)).ShouldAllBe(p => !p.ReserveCapped && p.ReservePercent < 100);

        // The hold level (the event alone) is what the battery is really kept at, and it was never near 100.
        points.ShouldAllBe(p => p.HoldPercent < 70);
        points.Last().At.ShouldBe(At(19, 30));
        points.Last().ReserveCapped.ShouldBeFalse();
    }

    [TestMethod]
    public void ACutOnlyFlagsTheFigureItCut_NotOneACheapWindowHasSinceBroughtDown()
    {
        // IOG, the event tomorrow at 19:30: the 05:30-19:30 stretch is cut to full, but the overnight cheap window
        // before it takes the figure for 20:00 tonight down to the floor, so that one is not a cut.
        List<VppForecastPoint> points = VppEventPlanner.Forecast(At(20), ExportEvent(At(19, 30, day: 1)), IogPrices(), Facts, TimeSpan.FromMinutes(30));

        VppForecastPoint tonight = points.First(p => p.At == At(20));
        tonight.ReservePercent.ShouldBe(20, 0.1);
        tonight.ReserveCapped.ShouldBeFalse();

        VppForecastPoint morning = points.First(p => p.At == At(6, 0, day: 1));
        morning.ReservePercent.ShouldBe(100);
        morning.ReserveCapped.ShouldBeTrue();
    }

    [TestMethod]
    public void ABoostInTheRunUp_CanPushTheReserveToTheCap_AndIsFlagged()
    {
        // The 20.4 kWh house, an event at 17:00 and nothing cheap to charge in: 14:00 needs 44.1% + 3 h of draw = 58.8%, not a cut.
        // A 12 kWh usage boost at 15:00-16:00 sits in what the battery must still carry, which takes it past full.
        VppEvent vppEvent = ExportEvent(At(17));
        VppEventPlanner.Forecast(At(14), vppEvent, [], Facts, TimeSpan.FromHours(1))[0].ReserveCapped.ShouldBeFalse();

        VppBatteryFacts boosted = Facts with { Boosts = [new HomeAssistant.Services.Energy.Auto.UsageBoost(At(15), At(16), 12)] };
        VppForecastPoint point = VppEventPlanner.Forecast(At(14), vppEvent, [], boosted, TimeSpan.FromHours(1))[0];

        point.ReservePercent.ShouldBe(100);
        point.ReserveCapped.ShouldBeTrue();
    }

    [TestMethod]
    public void AnEventTheBatteryCannotHold_IsFlaggedAsExceedingIt()
    {
        VppEventPlanner.EventExceedsBattery(ExportEvent(At(19, 30)), KevinFacts).ShouldBeFalse();
        VppEventPlanner.EventExceedsBattery(ExportEvent(At(19, 30), hours: 2), KevinFacts).ShouldBeTrue();
        VppEventPlanner.EventExceedsBattery(ExportEvent(At(19, 30)), new VppBatteryFacts(5, 5600, 20, 1.0, 5.0)).ShouldBeTrue();
    }

    private static BatteryZoneRule Zone(string id, BatteryZoneAction action, int target, int from, int to) => new()
    {
        Id = id,
        StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = from },
        EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = to },
        Action = action,
        TargetPercent = target,
        GraduatedTarget = action == BatteryZoneAction.Auto
    };

    private static async Task<BatteryPlanDto> PublishedPlanAsync(DateTimeOffset now, VppEvent vppEvent, params BatteryZoneRule[] rules)
    {
        (BatteryControlService sut, _, IBatteryDecisionApiClient decisions) = CreateController(now, vppEvent, 80, BatteryState.NormalTOU, false);
        sut.SetCurrentRules(new BatteryZoneRules { Rules = [.. rules] });

        await sut.SetBatteryState("unit test");

        BatteryPlanDto? published = null;
        foreach (NSubstitute.Core.ICall call in decisions.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "PostPlanAsync"))
        {
            published = (BatteryPlanDto)call.GetArguments()[1]!;
        }

        return published ?? throw new AssertFailedException("No plan was published");
    }

    [TestMethod]
    public async Task AnEventInsideAnAutoZone_PublishesNoReserveOrHoldPoints()
    {
        BatteryPlanDto plan = await PublishedPlanAsync(At(8), ExportEvent(At(17)), Zone("auto", BatteryZoneAction.Auto, 20, 0, 1440));

        plan.Event.ShouldNotBeNull();
        plan.Points.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnEventInAnAutoZone_PublishesNoPoints_EvenWhenTheRunUpIsManual()
    {
        // Manual (no rule) until 12:00, Auto from then on: the event at 17:00 is Auto's to plan.
        BatteryPlanDto plan = await PublishedPlanAsync(At(8), ExportEvent(At(17)), Zone("auto", BatteryZoneAction.Auto, 20, 720, 1440));

        plan.Points.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task UnderManualZones_ThePointsArePublished_WithTheirCappedFlag()
    {
        BatteryPlanDto plan = await PublishedPlanAsync(At(6), ExportEvent(At(19, 30)), ExportZone(30).Rules.ToArray());

        plan.Points.Count.ShouldBeGreaterThan(40);
        plan.Points.Last().At.ShouldBe(At(19, 30).UtcDateTime.ToString("O"));

        // 20.4 kWh and 3.68 kW: 24% for the event on top of the 20% floor, and 13.5 hours of draw from 06:00 does not fit.
        plan.Points[0].ReserveCapped.ShouldBeTrue();
        plan.Points[0].ReservePercent.ShouldBe(100);
        plan.Points.Last().ReserveCapped.ShouldBeFalse();
        plan.EventExceedsBattery.ShouldBeFalse();
    }

    [TestMethod]
    public async Task AnAutoZoneBeforeAManualOne_LeavesAGapInThePoints()
    {
        // Auto from 10:00 to 13:00 only; the event at 17:00 is in a manual stretch (no rule), so its points are kept,
        // except for the Auto stretch where the overlay does nothing.
        BatteryPlanDto plan = await PublishedPlanAsync(At(8), ExportEvent(At(17)), Zone("auto", BatteryZoneAction.Auto, 20, 600, 780));

        plan.Points.ShouldNotBeEmpty();
        List<DateTimeOffset> times = plan.Points.Select(p => DateTimeOffset.Parse(p.At)).ToList();
        times.ShouldContain(At(9, 45));
        times.ShouldNotContain(At(10));
        times.ShouldNotContain(At(12, 45));
        times.ShouldContain(At(13));
        times.Last().ShouldBe(At(17));
    }

    [TestMethod]
    public async Task EditingAnAutoZone_RepublishesThePlanAtOnce()
    {
        (BatteryControlService sut, _, IBatteryDecisionApiClient decisions) = CreateController(At(8), ExportEvent(At(17)), 80, BatteryState.NormalTOU, false);
        await sut.SetBatteryState("unit test");
        decisions.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "PostPlanAsync").ShouldBe(1);

        sut.SetCurrentRules(new BatteryZoneRules { Rules = [Zone("auto", BatteryZoneAction.Auto, 20, 0, 1440)] });
        await sut.SetBatteryState("unit test");

        BatteryPlanDto latest = (BatteryPlanDto)decisions.ReceivedCalls().Last(c => c.GetMethodInfo().Name == "PostPlanAsync").GetArguments()[1]!;
        latest.Points.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnUnreadableExportLimit_FallsBackToTheDefault_AndIsWarnedAboutOnce()
    {
        ILogger<BatteryControlService> logger = Substitute.For<ILogger<BatteryControlService>>();
        (BatteryControlService sut, IHomeBattery battery, _) = CreateController(At(14), ExportEvent(At(17)), 80, BatteryState.NormalTOU, false, logger);
        battery.MaximumExportRateW.Returns(0);

        await sut.SetBatteryState("unit test");
        await sut.SetBatteryState("unit test");

        CountLogs(logger, LogLevel.Warning, "export limit cannot be read").ShouldBe(1);
        CountLogs(logger, LogLevel.Information, "is sized at").ShouldBe(1);

        // Back to a live reading: noted once, and the next event size is logged again with the real figure.
        battery.MaximumExportRateW.Returns(5600);
        await sut.SetBatteryState("unit test");
        CountLogs(logger, LogLevel.Information, "reads 5600 W again").ShouldBe(1);
        CountLogs(logger, LogLevel.Information, "is sized at").ShouldBe(2);
    }

    [TestMethod]
    public async Task AReadableExportLimit_SizesTheEventFromIt_WithNoWarning()
    {
        ILogger<BatteryControlService> logger = Substitute.For<ILogger<BatteryControlService>>();
        (BatteryControlService sut, IHomeBattery battery, _) = CreateController(At(14), ExportEvent(At(17)), 80, BatteryState.NormalTOU, false, logger);
        battery.MaximumExportRateW.Returns(5600);

        await sut.SetBatteryState("unit test");

        CountLogs(logger, LogLevel.Warning, "export limit cannot be read").ShouldBe(0);
        CountLogs(logger, LogLevel.Information, "export limit 5600 W").ShouldBe(1);
    }

    private static int CountLogs(ILogger<BatteryControlService> logger, LogLevel level, string text) =>
        logger.ReceivedCalls().Count(call =>
            call.GetMethodInfo().Name == "Log"
            && call.GetArguments()[0] is LogLevel logged && logged == level
            && (call.GetArguments()[2]?.ToString() ?? string.Empty).Contains(text));

    private static (BatteryControlService Sut, IHomeBattery Battery, IBatteryDecisionApiClient Decisions) CreateController(
        DateTimeOffset now, VppEvent? vppEvent, double stateOfCharge, BatteryState state, bool isCarCharging,
        ILogger<BatteryControlService>? logger = null)
    {
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IScheduler>());
        services.AddSingleton(Substitute.For<IHomeBattery>());
        services.AddSingleton(Substitute.For<ICarCharger>());
        services.AddSingleton(Substitute.For<IElectricityMeter>());
        services.AddSingleton(logger ?? Substitute.For<ILogger<BatteryControlService>>());
        services.AddSingleton(Substitute.For<IBatteryRulesPersistenceService>());
        services.AddSingleton(Substitute.For<IElectricityRatesReader>());
        services.AddSingleton(Substitute.For<IDeviceSettingsPersistenceService>());
        services.AddSingleton(Substitute.For<IGracefulShutdownService>());
        services.AddSingleton(Substitute.For<IVppEventSource>());
        services.AddSingleton(Substitute.For<IBatteryDecisionApiClient>());
        services.AddSingleton(Substitute.For<HomeAssistant.Services.Energy.Auto.IAutoPlanService>());
        services.AddSingleton(new WebSynchronisationConfiguration { HouseId = "TEST" });
        services.AddSingleton<FakeTimeProvider>();
        services.AddSingleton<TimeProvider>(provider => provider.GetRequiredService<FakeTimeProvider>());
        services.AddSingleton<BatteryControlService>();
        ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<FakeTimeProvider>().SetSpecificDateTime(now);
        provider.GetRequiredService<IVppEventSource>().NextEvent(Arg.Any<DateTimeOffset>()).Returns(vppEvent);

        IHomeBattery battery = provider.GetRequiredService<IHomeBattery>();
        battery.CurrentChargePercent.Returns(stateOfCharge);
        battery.GetHomeBatteryState().Returns(state);
        battery.BatteryCapacitykWh.Returns(20.4);
        battery.MaximumExportRateW.Returns(3680);
        provider.GetRequiredService<ICarCharger>().ChargerCurrent.Returns(isCarCharging ? 16.0 : 0.0);

        BatteryControlService sut = provider.GetRequiredService<BatteryControlService>();
        sut.MarkAsInitialized();
        IBatteryDecisionApiClient decisions = provider.GetRequiredService<IBatteryDecisionApiClient>();
        decisions.PostDecisionsAsync(Arg.Any<string>(), Arg.Any<List<BatteryDecisionDto>>()).Returns(true);
        return (sut, battery, decisions);
    }
}
