using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Services.Notifications;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Notifications;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>The notification service end to end with fakes (the inverter, the heating), and the client that posts to <c>push-send</c> with its key.</summary>
[TestClass]
public sealed class PushNotificationFlowTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => London;
    }

    private sealed class RecordingApi : IPushNotificationApiClient
    {
        public List<PushSendRequestDto> Sent { get; } = [];

        public Task<bool> SendAsync(string houseId, PushSendRequestDto request)
        {
            Sent.Add(request);
            return Task.FromResult(true);
        }
    }

    private static DateTimeOffset Local(int month, int day, int hour, int minute = 0) => NotificationDeciderTests.Local(month, day, hour, minute);

    private static (PushNotificationService Service, Clock Clock, RecordingApi Api, IInverterHealthSource Inverter, HeatingFacts Heating, NotificationSentStore Sent) Build(
        DateTimeOffset now, NotificationSettingsDto? notifications = null)
    {
        Clock clock = new(now);
        RecordingApi api = new();
        IInverterHealthSource inverter = Substitute.For<IInverterHealthSource>();
        HeatingFacts heating = new();
        NotificationSentStore sent = new(Substitute.For<ILogger<NotificationSentStore>>(), null);
        IVppEventSource vpp = Substitute.For<IVppEventSource>();
        vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([]);
        vpp.CancelledEventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([]);
        IHomeBattery battery = Substitute.For<IHomeBattery>();
        battery.BatteryCapacitykWh.Returns(20);
        FakeDeviceSettingsPersistenceService settings = new() { Settings = new DeviceSettingsDto { Notifications = notifications ?? new NotificationSettingsDto { QuietHoursEnabled = false } } };
        PushNotificationService service = new(Substitute.For<IAutoPlanService>(), vpp, settings, battery, api, sent,
            new WebSynchronisationConfiguration { HouseId = "house-1" }, clock, Substitute.For<IScheduler>(),
            Substitute.For<ILogger<PushNotificationService>>(), Substitute.For<IGracefulShutdownService>(), inverter, heating, null, null, new EpisodeLedger(null, null));
        return (service, clock, api, inverter, heating, sent);
    }

    [TestMethod]
    public async Task AnInverterOutage_IsPostedOnce_WithHighUrgency_AndOneIdentityAcrossChecks()
    {
        DateTimeOffset start = Local(12, 3, 0, 0);
        (PushNotificationService service, Clock clock, RecordingApi api, IInverterHealthSource inverter, _, NotificationSentStore sent) = Build(start);
        inverter.GetInverterFacts().Returns(new InverterFacts(true, true, "ForceCharging", "NormalTOU", start, 40, 40));

        for (int minute = 0; minute < 5; minute++)
        {
            clock.Now = start.AddMinutes(minute);
            await service.CheckAsync();
        }

        api.Sent.Count.ShouldBe(1);
        api.Sent[0].Type.ShouldBe(NotificationTypes.InverterIgnoringCommands);
        api.Sent[0].Urgency.ShouldBe("high");
        api.Sent[0].Tag.ShouldBe(sent.Sent.Keys.Single());

        // It clears: one message, once.
        inverter.GetInverterFacts().Returns(new InverterFacts(false, false, null, null, null, null, 80));
        clock.Now = start.AddMinutes(30);
        await service.CheckAsync();
        clock.Now = start.AddMinutes(31);
        await service.CheckAsync();

        api.Sent.Count.ShouldBe(2);
        api.Sent[1].Title.ShouldBe("The inverter is obeying again");
    }

    [TestMethod]
    public async Task AThermometerGoingSilent_ComesFromTheHeatingFacts_AndIsToldOnce()
    {
        DateTimeOffset since = Local(12, 2, 10);
        (PushNotificationService service, Clock clock, RecordingApi api, _, HeatingFacts heating, _) = Build(since.AddMinutes(95));
        heating.Set(new HeatingFactsSnapshot(false, false, [new SilentThermometer("bedroom3", "Bedroom 3", since)], []));

        await service.CheckAsync();
        clock.Now = clock.Now.AddMinutes(1);
        await service.CheckAsync();

        api.Sent.Count.ShouldBe(1);
        api.Sent[0].Type.ShouldBe(NotificationTypes.ThermometerSilent);
        api.Sent[0].Body.ShouldContain("Bedroom 3 has not reported for 95 minutes");
        api.Sent[0].Url.ShouldBe("/heating");
    }

    [TestMethod]
    public async Task TheBoilerRelay_IsToldAboutOnlyAfterTenMinutesOfBeingUnavailable()
    {
        DateTimeOffset start = Local(12, 2, 18);
        (PushNotificationService service, Clock clock, RecordingApi api, _, HeatingFacts heating, _) = Build(start);
        heating.Set(new HeatingFactsSnapshot(true, true, [], []));

        for (int minute = 0; minute <= 12; minute++)
        {
            clock.Now = start.AddMinutes(minute);
            await service.CheckAsync();
        }

        api.Sent.Count.ShouldBe(1);
        api.Sent[0].Type.ShouldBe(NotificationTypes.BoilerRelayUnavailable);
    }

    [TestMethod]
    public async Task QuietHours_HoldTheThermometerAlertUntilMorning()
    {
        DateTimeOffset since = Local(12, 3, 1);
        (PushNotificationService service, Clock clock, RecordingApi api, _, HeatingFacts heating, _) = Build(since.AddMinutes(95), notifications: null);
        // The harness turned quiet hours off; build again with the defaults (never saved).
        (service, clock, api, _, heating, _) = Build(since.AddMinutes(95), new NotificationSettingsDto());
        heating.Set(new HeatingFactsSnapshot(false, false, [new SilentThermometer("bedroom3", "Bedroom 3", since)], []));

        await service.CheckAsync();
        api.Sent.ShouldBeEmpty();

        clock.Now = Local(12, 3, 7);
        await service.CheckAsync();
        api.Sent.Count.ShouldBe(1);
    }

    // ---- The client ----

    private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        public List<string> Keys { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? string.Empty);
            Keys.Add(request.Headers.TryGetValues("X-Push-Send-Key", out IEnumerable<string>? values) ? values.Single() : string.Empty);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private static PushNotificationApiClient Client(StubHandler handler, string key) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://functions.example") },
            new PushKeyStore(new PushConfiguration { SendKey = key }, Substitute.For<ILogger<PushKeyStore>>(), null),
            Substitute.For<ILogger<PushNotificationApiClient>>());

    [TestMethod]
    public async Task TheClient_SendsTheKeyInTheHeader_AndNeverInTheUrlOrBody()
    {
        StubHandler handler = new(HttpStatusCode.OK);

        bool sent = await Client(handler, "  secret-key  ").SendAsync("1234567", new PushSendRequestDto { Type = NotificationTypes.VppAnnounced, Title = "t", Body = "b" });

        sent.ShouldBeTrue();
        HttpRequestMessage request = handler.Requests.Single();
        handler.Keys.Single().ShouldBe("secret-key");
        request.RequestUri!.ToString().ShouldBe("https://functions.example/api/push-send?houseId=1234567");
        request.RequestUri.ToString().ShouldNotContain("secret-key");
        handler.Bodies.Single().ShouldNotContain("secret-key");
    }

    [TestMethod]
    public async Task WithoutAKey_NothingIsSent()
    {
        StubHandler handler = new(HttpStatusCode.OK);

        (await Client(handler, "").SendAsync("1234567", new PushSendRequestDto())).ShouldBeFalse();

        handler.Requests.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ARefusedKey_Or_APushServiceNotSetUp_IsNotSuccess()
    {
        (await Client(new StubHandler(HttpStatusCode.Unauthorized), "k").SendAsync("1", new PushSendRequestDto())).ShouldBeFalse();
        (await Client(new StubHandler(HttpStatusCode.ServiceUnavailable), "k").SendAsync("1", new PushSendRequestDto())).ShouldBeFalse();
    }
}
