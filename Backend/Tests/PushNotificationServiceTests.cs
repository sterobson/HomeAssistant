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
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>The service around the decider: posting, remembering what was sent, retrying, and reading the projection.</summary>
[TestClass]
public sealed class PushNotificationServiceTests
{
    private const double CapacityKwh = 20;

    private sealed class Harness
    {
        public Clock Clock { get; }
        public IAutoPlanService AutoPlans { get; } = Substitute.For<IAutoPlanService>();
        public IVppEventSource VppEvents { get; } = Substitute.For<IVppEventSource>();
        public FakeDeviceSettingsPersistenceService Settings { get; } = new();
        public IHomeBattery Battery { get; } = Substitute.For<IHomeBattery>();
        public RecordingApi Api { get; } = new();
        public NotificationSentStore Sent { get; }
        public IInverterHealthSource Inverter { get; } = Substitute.For<IInverterHealthSource>();
        public HeatingFacts Heating { get; } = new();
        public EpisodeLedger Episodes { get; } = new(null, null);
        public PushNotificationService Service { get; }

        public Harness(DateTimeOffset now, string? sentPath = null)
        {
            Clock = new Clock(now);
            Battery.BatteryCapacitykWh.Returns(CapacityKwh);
            VppEvents.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([]);
            VppEvents.CancelledEventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([]);
            Settings.Settings = new DeviceSettingsDto { Notifications = new NotificationSettingsDto { QuietHoursEnabled = false } };
            Sent = new NotificationSentStore(Substitute.For<ILogger<NotificationSentStore>>(), sentPath);
            Service = new PushNotificationService(AutoPlans, VppEvents, Settings, Battery, Api, Sent,
                new WebSynchronisationConfiguration { HouseId = "house-1" }, Clock, Substitute.For<IScheduler>(),
                Substitute.For<ILogger<PushNotificationService>>(), Substitute.For<IGracefulShutdownService>(), Inverter, Heating, null, null, Episodes);
        }

        public void HasEvent(VppEvent vppEvent) =>
            VppEvents.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([vppEvent]);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => London;
    }

    private sealed class RecordingApi : IPushNotificationApiClient
    {
        public List<PushSendRequestDto> Sent { get; } = [];

        public bool Succeeds { get; set; } = true;

        public Task<bool> SendAsync(string houseId, PushSendRequestDto request)
        {
            houseId.ShouldBe("house-1");
            Sent.Add(request);
            return Task.FromResult(Succeeds);
        }
    }

    private static DateTimeOffset Local(int month, int day, int hour, int minute = 0) => NotificationDeciderTests.Local(month, day, hour, minute);

    private static VppEvent Export(DateTimeOffset start) => new(start, start.AddHours(1), VppEventDirection.Export, false);

    /// <summary>A projection with every half hour importing 1 kWh at 35p, so tonight is over the default threshold.</summary>
    private static AutoProjection ImportingProjection(DateTimeOffset from, DateTimeOffset madeAt)
    {
        List<AutoSlot> slots = [];
        List<PlannedSlot> planned = [];
        for (int i = 0; i < 20; i++)
        {
            DateTimeOffset start = from.AddMinutes(30 * i);
            slots.Add(new AutoSlot(start, 0.5, 35, 12, 0, 0.5, false, false, new SlotRule.Free()));
            planned.Add(new PlannedSlot(start, 0.5, AutoAction.SelfUse, 10, 8, 0, 0.5, 1, 0, 0, 35, "test"));
        }

        return new AutoProjection(slots, new AutoPlan(planned, 0), madeAt);
    }

    [TestMethod]
    public async Task ANotificationThatIsAccepted_IsRememberedAndNeverPostedAgain()
    {
        Harness h = new(Local(12, 2, 10));
        h.HasEvent(Export(Local(12, 3, 17)));

        await h.Service.CheckAsync();
        await h.Service.CheckAsync();
        h.Clock.Now = h.Clock.Now.AddMinutes(1);
        await h.Service.CheckAsync();

        h.Api.Sent.Count.ShouldBe(1);
        h.Api.Sent[0].Type.ShouldBe(NotificationTypes.VppAnnounced);
        h.Api.Sent[0].Title.ShouldBe("VPP event announced");
        h.Api.Sent[0].Url.ShouldBe("/battery");
        h.Sent.Sent.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task AFailedPost_IsNotMarkedSent_AndIsTriedAgainOnlyAfterAWait()
    {
        Harness h = new(Local(12, 2, 10));
        h.HasEvent(Export(Local(12, 3, 17)));
        h.Api.Succeeds = false;

        await h.Service.CheckAsync();
        h.Clock.Now = h.Clock.Now.AddMinutes(1);
        await h.Service.CheckAsync(); // inside the wait: not tried
        h.Api.Sent.Count.ShouldBe(1);
        h.Sent.Sent.ShouldBeEmpty();

        h.Api.Succeeds = true;
        h.Clock.Now = h.Clock.Now.Add(PushNotificationService.RetryAfter);
        await h.Service.CheckAsync();

        h.Api.Sent.Count.ShouldBe(2);
        h.Sent.Sent.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task DuringQuietHours_NothingIsPosted_AndItGoesOutWhenTheyEnd()
    {
        Harness h = new(Local(12, 3, 2));
        h.Settings.Settings = new DeviceSettingsDto(); // never saved: the defaults, quiet 23:00 to 07:00
        h.HasEvent(Export(Local(12, 3, 17)));

        await h.Service.CheckAsync();
        h.Api.Sent.ShouldBeEmpty();
        h.Sent.Sent.ShouldBeEmpty();

        h.Clock.Now = Local(12, 3, 7);
        await h.Service.CheckAsync();
        h.Api.Sent.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task TheOwnersThresholdFromTheSettings_DecidesTheImportCostNotification()
    {
        DateTimeOffset now = Local(12, 2, 15);
        Harness h = new(now);
        h.AutoPlans.LatestProjection.Returns(ImportingProjection(now, now)); // 14 slots from 17:00, 1 kWh at 35p each: 490p
        h.Settings.Settings = new DeviceSettingsDto { Notifications = new NotificationSettingsDto { QuietHoursEnabled = false, ImportCostThresholdPence = 600 } };

        await h.Service.CheckAsync();
        h.Api.Sent.Where(r => r.Type == NotificationTypes.ImportCostHigh).ShouldBeEmpty();

        h.Settings.Settings = new DeviceSettingsDto { Notifications = new NotificationSettingsDto { QuietHoursEnabled = false, ImportCostThresholdPence = 400 } };
        await h.Service.CheckAsync();
        h.Api.Sent.Single(r => r.Type == NotificationTypes.ImportCostHigh).Body.ShouldContain("£4.90");
    }

    [TestMethod]
    public async Task AStaleProjection_IsNotTrusted()
    {
        DateTimeOffset now = Local(12, 2, 15);
        Harness h = new(now);
        h.AutoPlans.LatestProjection.Returns(ImportingProjection(now, now.AddHours(-2)));

        await h.Service.CheckAsync();

        h.Api.Sent.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AnUnreadableSettingsCache_PostsNothingAndDoesNotThrow()
    {
        Harness h = new(Local(12, 2, 10));
        h.HasEvent(Export(Local(12, 3, 17)));
        h.Settings.ThrowOnGet = true;

        await h.Service.CheckAsync();

        h.Api.Sent.ShouldBeEmpty();
    }

    [TestMethod]
    public void TheProjectionsSlotsAreReadAsPercentOfTheBattery_AndPastSlotsDropped()
    {
        DateTimeOffset now = Local(12, 2, 15, 15);
        AutoProjection projection = ImportingProjection(Local(12, 2, 14, 30), now);

        List<ProjectedSlot> slots = PushNotificationService.ToProjectedSlots(projection, CapacityKwh, now);

        slots[0].Start.ShouldBe(Local(12, 2, 15)); // 14:30 and 14:30+30 ended before 15:15; the 15:00 slot is still running
        slots[0].SocStartPercent.ShouldBe(50, 0.001);
        slots[0].SocEndPercent.ShouldBe(40, 0.001);
        slots[0].ImportPence.ShouldBe(35);
        slots[0].ExportPence.ShouldBe(12);
        slots[0].ImportKwh.ShouldBe(1);
        slots.Count.ShouldBe(19);
    }

    [TestMethod]
    public async Task WhatWasSent_SurvivesARestart_AndOldKeysAreForgotten()
    {
        string path = Path.Combine(Path.GetTempPath(), "notifications-sent-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Harness first = new(Local(12, 2, 10), path);
            first.HasEvent(Export(Local(12, 3, 17)));
            await first.Service.CheckAsync();
            first.Api.Sent.Count.ShouldBe(1);

            // A restart: new objects, the same file.
            Harness second = new(Local(12, 2, 10, 5), path);
            second.HasEvent(Export(Local(12, 3, 17)));
            await second.Service.CheckAsync();
            second.Api.Sent.ShouldBeEmpty();

            NotificationSentStore store = new(Substitute.For<ILogger<NotificationSentStore>>(), path);
            await store.MarkSentAsync("later", Local(12, 2, 10).Add(NotificationSentStore.KeepFor).AddDays(1));
            new NotificationSentStore(Substitute.For<ILogger<NotificationSentStore>>(), path).Sent.Keys.ShouldBe(["later"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void AnUnreadableSentFile_MeansNothingIsMarkedSent()
    {
        string path = Path.Combine(Path.GetTempPath(), "notifications-sent-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ not json");

            new NotificationSentStore(Substitute.For<ILogger<NotificationSentStore>>(), path).Sent.ShouldBeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
