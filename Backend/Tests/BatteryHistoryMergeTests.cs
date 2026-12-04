using HomeAssistant.Services.Energy;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Reading = HomeAssistant.Shared.Energy.BatteryHistoryMerge.Reading;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-03 17:35 UTC: Home Assistant restarted, the app backfilled today and the Functions app deleted every stored point of the day
/// before it wrote the recorder's, which holds only changes. The app's ten-minute readings were all gone: the stored day went from
/// 16:45:33 (51%) to 17:45:46, and the page showed nothing new for an hour (HOME-ASSISTANT.md gotcha 57). <see cref="BatteryHistoryMerge"/>
/// decides which stored points survive a backfill now.
/// </summary>
[TestClass]
public class BatteryHistoryMergeTests
{
    private static readonly DateTimeOffset Day = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

    private static Reading At(int hour, int minute, int second, double percent) =>
        new(Day.AddHours(hour).AddMinutes(minute).AddSeconds(second), percent);

    /// <summary>The readings the app stored 16:45 to 18:35 on 2026-12-03, with the change push at 18:11:06.</summary>
    private static List<Reading> TheDaysStoredReadings()
    {
        return
        [
            At(16, 45, 33, 51), At(16, 55, 33, 51), At(17, 5, 34, 51), At(17, 15, 35, 51), At(17, 25, 35, 51),
            At(17, 35, 46, 51), At(17, 45, 46, 51), At(17, 55, 46, 51), At(18, 5, 49, 51),
            At(18, 11, 6, 50), At(18, 21, 6, 50), At(18, 31, 8, 50)
        ];
    }

    [TestMethod]
    public void TheRecordersChanges_DoNotDeleteTheTenMinuteReadingsBetweenThem()
    {
        List<Reading> stored = TheDaysStoredReadings();
        // What the recorder holds: the two changes only.
        List<Reading> recorder = [At(16, 45, 31, 51), At(18, 11, 5, 50)];

        IReadOnlyList<int> delete = BatteryHistoryMerge.StoredPointsToDelete(stored, recorder);

        // Only the points the recorder repeats go: the one at 16:45:33 (same level, 2 s after the recorder's) and the one at 18:11:06.
        delete.Select(i => stored[i]).ShouldBe([At(16, 45, 33, 51), At(18, 11, 6, 50)]);
    }

    [TestMethod]
    public void AfterTheMerge_NoGapInTheDayIsLongerThanTenMinutes()
    {
        List<Reading> stored = TheDaysStoredReadings();
        List<Reading> recorder = [At(16, 45, 31, 51), At(18, 11, 5, 50)];

        IReadOnlyList<int> delete = BatteryHistoryMerge.StoredPointsToDelete(stored, recorder);
        List<Reading> day = [.. stored.Where((_, i) => !delete.Contains(i)), .. recorder];
        day.Sort((a, b) => a.At.CompareTo(b.At));

        for (int i = 1; i < day.Count; i++)
        {
            (day[i].At - day[i - 1].At).ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(10).Add(TimeSpan.FromSeconds(30)),
                $"the gap before {day[i].At:HH:mm:ss}");
        }
    }

    [TestMethod]
    public void AStoredReadingTheRecorderContradicts_IsDeleted()
    {
        // The recorder says 51 all through; a stored 40 at 17:00 is wrong (for example a failed read posted as a level).
        List<Reading> stored = [At(17, 0, 0, 40), At(17, 10, 0, 51)];
        List<Reading> recorder = [At(16, 45, 0, 51), At(18, 0, 0, 49)];

        BatteryHistoryMerge.StoredPointsToDelete(stored, recorder).ShouldBe([0]);
    }

    [TestMethod]
    public void AStoredReadingBeforeTheRecordersFirstPoint_IsKept()
    {
        // The recorder has lost the start of the day: it says nothing about it.
        List<Reading> stored = [At(2, 0, 0, 80), At(6, 0, 0, 75)];
        List<Reading> recorder = [At(10, 0, 0, 60)];

        BatteryHistoryMerge.StoredPointsToDelete(stored, recorder).ShouldBeEmpty();
    }

    [TestMethod]
    public void AfterTheRecordersLastChange_TheLevelItHeldIsWhatCounts()
    {
        List<Reading> recorder = [At(10, 0, 0, 60)];
        List<Reading> stored = [At(12, 0, 0, 60), At(13, 0, 0, 52)];

        BatteryHistoryMerge.StoredPointsToDelete(stored, recorder).ShouldBe([1]);
    }

    [TestMethod]
    public void ASimplifiedReplacementIsALineNotAStep_SoAReadingOnTheLineIsKept()
    {
        // The simplifier drops the points between 60% at 10:00 and 50% at 11:00 because they lie on the line.
        List<Reading> recorder = [At(10, 0, 0, 60), At(11, 0, 0, 50)];
        List<Reading> stored = [At(10, 30, 0, 55), At(10, 30, 0, 52), At(10, 30, 0, 60)];

        // 55 is on the line; 60 is what a step would say; 52 is neither.
        BatteryHistoryMerge.StoredPointsToDelete(stored, recorder).ShouldBe([1]);
    }

    [TestMethod]
    public void AnEmptyReplacementOrAnEmptyDay_DeletesNothing()
    {
        BatteryHistoryMerge.StoredPointsToDelete([At(1, 0, 0, 50)], []).ShouldBeEmpty("an empty read must never blank a day");
        BatteryHistoryMerge.StoredPointsToDelete([], [At(1, 0, 0, 50)]).ShouldBeEmpty();
    }

    [TestMethod]
    public void MergingTwice_ChangesNothingTheSecondTime()
    {
        List<Reading> stored = TheDaysStoredReadings();
        List<Reading> recorder = [At(16, 45, 31, 51), At(18, 11, 5, 50)];

        IReadOnlyList<int> first = BatteryHistoryMerge.StoredPointsToDelete(stored, recorder);
        List<Reading> afterFirst = [.. stored.Where((_, i) => !first.Contains(i)), .. recorder];

        // The second time, the only points it would delete are the replacement's own, which the endpoint writes straight back
        // (an upsert by time); none of the ten-minute readings is touched.
        IReadOnlyList<int> second = BatteryHistoryMerge.StoredPointsToDelete(afterFirst, recorder);
        second.Select(i => afterFirst[i]).ShouldAllBe(r => recorder.Contains(r));
    }

    // --- the app's push loop: a failed push is retried in a minute, not at once, for ever ---

    private static BatteryHistoryPushService NewPushService(
        IBatteryHistoryApiClient api, CancellationTokenSource shutdown, double? charge = 51)
    {
        Devices.Batteries.IHomeBattery battery = Substitute.For<Devices.Batteries.IHomeBattery>();
        battery.CurrentChargePercent.Returns(charge);
        HomeAssistant.Services.IGracefulShutdownService shutdownService = Substitute.For<HomeAssistant.Services.IGracefulShutdownService>();
        shutdownService.ShutdownToken.Returns(shutdown.Token);
        return new BatteryHistoryPushService(battery, api, new WebSynchronisationConfiguration { HouseId = "house" },
            TimeProvider.System, NullLogger<BatteryHistoryPushService>.Instance, shutdownService);
    }

    [TestMethod]
    public async Task AFailedPush_IsRetriedAfterAWait_NotInATightLoop()
    {
        IBatteryHistoryApiClient api = Substitute.For<IBatteryHistoryApiClient>();
        api.PostBatteryStateAsync(default!, default, default, default!).ReturnsForAnyArgs(Task.FromException(new HttpRequestException("down")));
        using CancellationTokenSource shutdown = new();
        BatteryHistoryPushService service = NewPushService(api, shutdown);

        service.Initialize();
        await Task.Delay(400);
        shutdown.Cancel();

        await api.ReceivedWithAnyArgs(1).PostBatteryStateAsync(default!, default, default, default!);
    }

    [TestMethod]
    public async Task TheFirstReadingAfterAStart_IsPushedAtOnce()
    {
        IBatteryHistoryApiClient api = Substitute.For<IBatteryHistoryApiClient>();
        using CancellationTokenSource shutdown = new();
        BatteryHistoryPushService service = NewPushService(api, shutdown);

        service.Initialize();
        await Task.Delay(400);
        shutdown.Cancel();

        await api.Received(1).PostBatteryStateAsync("house", 51, null, Arg.Any<string>());
    }
}
