using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-01 to 02: the inverter came back from a firmware update "Locked", accepted every mode write, showed it for
/// about 13 s and reverted it, and the controller wrote again on each revert (2,938 times overnight). These pin that an
/// inverter which ignores commands is noticed once and written to at a backed-off pace, that one which obeys is not
/// warned about, and that the lock state is reported.
/// </summary>
[TestClass]
public sealed class InverterObedienceTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 22, 0, 0, TimeSpan.Zero);

    // ===== The guard on its own =====

    [TestMethod]
    public void AGuard_WaitsForTheReadBack_AndConcludesNothingBeforeIt()
    {
        BatteryWriteGuard guard = new();
        guard.NoteSent(BatteryState.ForceCharging, Start);

        // The inverter still shows what it was told for ~13 s, so +2 s says nothing; neither does the use-mode half-way state.
        WriteAssessment early = guard.Assess(BatteryState.ForceCharging, BatteryState.ForceCharging, Start.AddSeconds(2));
        early.Verdict.ShouldBe(WriteVerdict.WaitForReadBack);
        early.HeldNow.ShouldBeFalse();

        // Reverted at +13 s: still no verdict, and nothing is sent again.
        WriteAssessment reverted = guard.Assess(BatteryState.ForceCharging, BatteryState.NormalTOU, Start.AddSeconds(15));
        reverted.Verdict.ShouldBe(WriteVerdict.WaitForReadBack);
        reverted.RevertedNow.ShouldBeFalse();
        guard.InOutage.ShouldBeFalse();
    }

    [TestMethod]
    public void AGuard_BacksOffFromOneMinuteDoublingToTenMinutes()
    {
        BatteryWriteGuard guard = new();
        DateTimeOffset now = Start;
        List<TimeSpan> backOffs = [];

        for (int i = 0; i < 7; i++)
        {
            guard.Assess(BatteryState.ForceCharging, BatteryState.NormalTOU, now).Verdict.ShouldBe(WriteVerdict.Send);
            guard.NoteSent(BatteryState.ForceCharging, now);

            now = now.AddSeconds(30);
            WriteAssessment verdict = guard.Assess(BatteryState.ForceCharging, BatteryState.NormalTOU, now);
            verdict.RevertedNow.ShouldBeTrue();
            verdict.Verdict.ShouldBe(WriteVerdict.BackedOff);
            backOffs.Add(guard.CurrentBackOff);

            // Still held back a second before it ends, and free to send a second after.
            guard.Assess(BatteryState.ForceCharging, BatteryState.NormalTOU, now + guard.CurrentBackOff - TimeSpan.FromSeconds(1))
                .Verdict.ShouldBe(WriteVerdict.BackedOff);
            now += guard.CurrentBackOff + TimeSpan.FromSeconds(1);
        }

        backOffs.ShouldBe([
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8),
            TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10)]);
    }

    [TestMethod]
    public void AGuard_WarnsOncePerOutage_EvenWhenTheWantedStateChanges()
    {
        BatteryWriteGuard guard = new();
        guard.NoteSent(BatteryState.ForceCharging, Start);
        WriteAssessment first = guard.Assess(BatteryState.ForceCharging, BatteryState.NormalTOU, Start.AddSeconds(30));
        first.WarnNow.ShouldBeTrue();

        // A different state is wanted: the back-off ends, so it may be sent at once; its revert is the same outage.
        guard.Assess(BatteryState.ForceDischarging, BatteryState.NormalTOU, Start.AddSeconds(40)).Verdict.ShouldBe(WriteVerdict.Send);
        guard.NoteSent(BatteryState.ForceDischarging, Start.AddSeconds(40));
        WriteAssessment second = guard.Assess(BatteryState.ForceDischarging, BatteryState.NormalTOU, Start.AddSeconds(70));
        second.RevertedNow.ShouldBeTrue();
        second.WarnNow.ShouldBeFalse();
        guard.CurrentBackOff.ShouldBe(BatteryWriteGuard.InitialBackOff);
    }

    [TestMethod]
    public void AGuard_ClearsTheOutage_AsSoonAsACommandHolds()
    {
        BatteryWriteGuard guard = new();
        guard.NoteSent(BatteryState.ForceCharging, Start);
        guard.Assess(BatteryState.ForceCharging, BatteryState.NormalTOU, Start.AddSeconds(30)).WarnNow.ShouldBeTrue();

        DateTimeOffset retry = Start.AddMinutes(2);
        guard.Assess(BatteryState.ForceCharging, BatteryState.NormalTOU, retry).Verdict.ShouldBe(WriteVerdict.Send);
        guard.NoteSent(BatteryState.ForceCharging, retry);

        WriteAssessment held = guard.Assess(BatteryState.ForceCharging, BatteryState.ForceCharging, retry.AddSeconds(30));
        held.HeldNow.ShouldBeTrue();
        guard.InOutage.ShouldBeFalse();

        // And the next time it reverts, that is a fresh outage with the first back-off.
        guard.NoteSent(BatteryState.ForceDischarging, retry.AddMinutes(5));
        WriteAssessment again = guard.Assess(BatteryState.ForceDischarging, BatteryState.NormalTOU, retry.AddMinutes(5).AddSeconds(30));
        again.WarnNow.ShouldBeTrue();
        guard.CurrentBackOff.ShouldBe(BatteryWriteGuard.InitialBackOff);
    }

    // ===== The controller against an inverter that behaves like the real fault =====

    [TestMethod]
    public async Task AnInverterThatRevertsEveryWrite_IsWarnedAboutOnce_AndWrittenToAtABackedOffPace()
    {
        (BatteryControlService sut, RevertingInverter inverter, CapturingLogger<BatteryControlService> log, IBatteryDecisionApiClient decisions, FakeTimeProvider time) =
            Create(revertsAfter: TimeSpan.FromSeconds(13), lockState: "Locked");

        // A pass every 5 s for two hours (the revert itself also prompts one, as the use-mode change did), where the old
        // code wrote on nearly every one: ~13 s of showing the state, then a revert, then a write again.
        for (int second = 0; second < 2 * 3600; second += 5)
        {
            time.SetSpecificDateTime(Start.AddSeconds(second));
            await sut.SetBatteryState("test pass");
        }

        log.Count(LogLevel.Warning, "reverted the battery mode").ShouldBe(1);
        log.Entries.Single(e => e.Message.Contains("reverted the battery mode")).Message
            .ShouldContain("wanted ForceCharging, reads NormalTOU");
        log.Entries.Single(e => e.Message.Contains("reverted the battery mode")).Message.ShouldContain("Locked");

        // 1, 2, 4, 8 then every 10 minutes: about 14 writes in two hours, against ~400 without the back-off.
        inverter.Writes.ShouldBeInRange(5, 20);

        // One decision per write, not one per revert.
        await decisions.Received(inverter.Writes).PostDecisionsAsync("TEST", Arg.Any<List<BatteryDecisionDto>>());
    }

    [TestMethod]
    public async Task AWriteThatHolds_ProducesNoWarning_AndOnlyOneWrite()
    {
        (BatteryControlService sut, RevertingInverter inverter, CapturingLogger<BatteryControlService> log, _, FakeTimeProvider time) =
            Create(revertsAfter: null, lockState: "Unlocked");

        for (int second = 0; second < 600; second += 5)
        {
            time.SetSpecificDateTime(Start.AddSeconds(second));
            await sut.SetBatteryState("test pass");
        }

        inverter.Writes.ShouldBe(1);
        log.Entries.Where(e => e.Level >= LogLevel.Warning).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task ABackedOffRevert_IsPublishedForTheBatteryPage_AndClearedOnceTheInverterObeys()
    {
        (BatteryControlService sut, RevertingInverter inverter, _, IBatteryDecisionApiClient decisions, FakeTimeProvider time) =
            Create(revertsAfter: TimeSpan.FromSeconds(13), lockState: "Unlocked");

        for (int second = 0; second < 120; second += 5)
        {
            time.SetSpecificDateTime(Start.AddSeconds(second));
            await sut.SetBatteryState("test pass");
        }

        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p =>
            p.Inverter != null && p.Inverter.IgnoringCommands && !p.Inverter.Locked
            && p.Inverter.Wanted == "ForceCharging" && p.Inverter.Reads == "NormalTOU"));

        // The inverter starts obeying: the next write holds, and the warning is withdrawn.
        inverter.RevertsAfter = null;
        decisions.ClearReceivedCalls();
        for (int second = 120; second < 400; second += 5)
        {
            time.SetSpecificDateTime(Start.AddSeconds(second));
            await sut.SetBatteryState("test pass");
        }

        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p => p.Inverter == null));
    }

    [TestMethod]
    public async Task WithOnlyTheInvertersOwnChangesAndTheSchedulerPrompting_TheRevertIsStillFoundAndRetried()
    {
        // Like production: nothing runs a pass but the inverter's own state changes (the use-mode change after a write,
        // and again after the revert) and the wake-ups the controller asks the scheduler for. Without the wake-up, the
        // pass at the revert is inside the read-back window, nothing judges the write, and nothing is ever warned about.
        HistoricalScheduler scheduler = new(Start);
        (BatteryControlService sut, RevertingInverter inverter, CapturingLogger<BatteryControlService> log, _, FakeTimeProvider time) =
            Create(revertsAfter: TimeSpan.FromSeconds(13), lockState: "Unlocked", scheduler);

        await sut.SetBatteryState("app startup");
        BatteryState lastSeen = inverter.GetHomeBatteryState();
        int warningsAtOneMinute = -1;
        for (int second = 1; second <= 1200; second++)
        {
            DateTimeOffset at = Start.AddSeconds(second);
            time.SetSpecificDateTime(at);
            BatteryState seen = inverter.GetHomeBatteryState();
            if (seen != lastSeen)
            {
                lastSeen = seen;
                await sut.SetBatteryState("battery use mode changed");
            }

            scheduler.AdvanceTo(at);
            await Task.Yield();
            if (second == 60)
            {
                warningsAtOneMinute = log.Count(LogLevel.Warning, "reverted the battery mode");
            }
        }

        warningsAtOneMinute.ShouldBe(1);
        log.Count(LogLevel.Warning, "reverted the battery mode").ShouldBe(1);

        // Sends at about 0 s, 90 s, 4 min, 8.5 min and 17 min (back-offs 1, 2, 4, 8 minutes): retried, but not in a loop.
        inverter.Writes.ShouldBeInRange(4, 6);
    }

    [TestMethod]
    public async Task ABackOffEndsWhenTheInverterIsUnlocked_SoAWriteCanBeTriedAtOnce()
    {
        (BatteryControlService sut, RevertingInverter inverter, _, _, FakeTimeProvider time) =
            Create(revertsAfter: TimeSpan.FromSeconds(13), lockState: "Locked");

        for (int second = 0; second <= 100; second += 5)
        {
            time.SetSpecificDateTime(Start.AddSeconds(second));
            await sut.SetBatteryState("test pass");
        }

        // Written at 0 s and again at 90 s (after the 1-minute back-off); the next is due about 2 minutes after 120 s.
        inverter.Writes.ShouldBe(2);
        time.SetSpecificDateTime(Start.AddSeconds(125));
        await sut.SetBatteryState("test pass");
        inverter.Writes.ShouldBe(2);

        inverter.LockState = "Unlocked";
        inverter.RevertsAfter = null;
        time.SetSpecificDateTime(Start.AddSeconds(130));
        await sut.SetBatteryState("inverter lock state changed");
        inverter.Writes.ShouldBe(3);
    }

    [TestMethod]
    public async Task ALockEntityThatBlipsToUnavailable_DoesNotWarnAgainOrWithdrawTheWarning()
    {
        (BatteryControlService sut, RevertingInverter inverter, CapturingLogger<BatteryControlService> log, IBatteryDecisionApiClient decisions, FakeTimeProvider time) =
            Create(revertsAfter: null, lockState: "Locked");
        await sut.SetBatteryState("test pass");

        foreach (string blip in new[] { "unavailable", "unknown", "", null! })
        {
            inverter.LockState = blip;
            time.SetSpecificDateTime(time.GetUtcNow().AddSeconds(5));
            await sut.SetBatteryState("inverter lock state changed");
        }

        inverter.LockState = "Locked";
        time.SetSpecificDateTime(time.GetUtcNow().AddSeconds(5));
        await sut.SetBatteryState("inverter lock state changed");

        log.Count(LogLevel.Warning, "The inverter is locked").ShouldBe(1);
        log.Entries.Count(e => e.Message.Contains("no longer locked")).ShouldBe(0);
        await decisions.DidNotReceive().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p => p.Inverter == null && false));
    }

    [TestMethod]
    public async Task TheFirstPlanAfterAStart_IsPostedOnceAtTheEndOfTheFirstPass_WithNoInverterProblem()
    {
        (BatteryControlService sut, _, _, IBatteryDecisionApiClient decisions, FakeTimeProvider time) =
            Create(revertsAfter: null, lockState: "Unlocked");

        await sut.SetBatteryState("app startup");
        time.SetSpecificDateTime(Start.AddSeconds(5));
        await sut.SetBatteryState("test pass");

        await decisions.Received(1).PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p => p.Inverter == null));
    }

    [TestMethod]
    [DataRow("Locked", true)]
    [DataRow("Unlocked", true)]
    [DataRow("Unlocked - Advanced", true)]
    [DataRow("unavailable", false)]
    [DataRow("Unknown", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void OnlyARealReadingOfTheLockCountsAsInformation(string? lockState, bool expected)
    {
        BatteryControlService.IsLockReading(lockState).ShouldBe(expected);
    }

    // ===== The lock state =====

    [TestMethod]
    public async Task ALockedInverter_IsWarnedAboutOnce_AndPublished()
    {
        (BatteryControlService sut, RevertingInverter inverter, CapturingLogger<BatteryControlService> log, IBatteryDecisionApiClient decisions, FakeTimeProvider time) =
            Create(revertsAfter: null, lockState: "Locked");

        for (int second = 0; second < 60; second += 5)
        {
            time.SetSpecificDateTime(Start.AddSeconds(second));
            await sut.SetBatteryState("test pass");
        }

        log.Count(LogLevel.Warning, "The inverter is locked").ShouldBe(1);
        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p =>
            p.Inverter != null && p.Inverter.Locked && p.Inverter.LockState == "Locked" && !p.Inverter.IgnoringCommands));

        // Unlocking withdraws it.
        inverter.LockState = "Unlocked - Advanced";
        time.SetSpecificDateTime(Start.AddSeconds(60));
        await sut.SetBatteryState("inverter lock state changed");
        await decisions.Received().PostPlanAsync("TEST", Arg.Is<BatteryPlanDto>(p => p.Inverter == null));
        log.Count(LogLevel.Warning, "The inverter is locked").ShouldBe(1);
    }

    [TestMethod]
    [DataRow("Locked", true)]
    [DataRow("locked", true)]
    [DataRow("Unlocked", false)]
    [DataRow("Unlocked - Advanced", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void OnlyLockedCountsAsLocked(string? lockState, bool expected)
    {
        BatteryControlService.IsLocked(lockState).ShouldBe(expected);
    }

    // ===== Setup =====

    private static (BatteryControlService Sut, RevertingInverter Inverter, CapturingLogger<BatteryControlService> Log, IBatteryDecisionApiClient Decisions, FakeTimeProvider Time)
        Create(TimeSpan? revertsAfter, string lockState, IScheduler? scheduler = null)
    {
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Start);
        RevertingInverter inverter = new(time) { RevertsAfter = revertsAfter, LockState = lockState, CurrentChargePercent = 40 };

        ICarCharger car = Substitute.For<ICarCharger>();
        car.ChargerCurrent.Returns(0.0);
        IBatteryDecisionApiClient decisions = Substitute.For<IBatteryDecisionApiClient>();
        decisions.PostDecisionsAsync(Arg.Any<string>(), Arg.Any<List<BatteryDecisionDto>>()).Returns(true);
        CapturingLogger<BatteryControlService> log = new();

        BatteryControlService sut = new(
            scheduler ?? Substitute.For<IScheduler>(), Substitute.For<IElectricityMeter>(), inverter, car, log, time,
            Substitute.For<IBatteryRulesPersistenceService>(), Substitute.For<IElectricityRatesReader>(),
            Substitute.For<IDeviceSettingsPersistenceService>(), Substitute.For<IGracefulShutdownService>(),
            Substitute.For<IVppEventSource>(), decisions, new WebSynchronisationConfiguration { HouseId = "TEST" },
            Substitute.For<HomeAssistant.Services.Energy.Auto.IAutoPlanService>());
        sut.MarkAsInitialized();
        sut.SetCurrentRules(new BatteryZoneRules
        {
            Rules =
            [
                new BatteryZoneRule
                {
                    Id = "cheap-import",
                    StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 0 },
                    EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 1440 },
                    Action = BatteryZoneAction.Import,
                    TargetPercent = 100
                }
            ]
        });
        return (sut, inverter, log, decisions, time);
    }

    /// <summary>
    /// An inverter like the real one while Locked: a write shows at once, then reverts to what it was a few seconds later
    /// (the next read after that sees the old state). With <see cref="RevertsAfter"/> null it keeps what it is told.
    /// </summary>
    private sealed class RevertingInverter(FakeTimeProvider time) : IHomeBattery
    {
        private BatteryState _state = BatteryState.NormalTOU;
        private BatteryState _revertTo = BatteryState.NormalTOU;
        private DateTimeOffset? _revertAt;

        public TimeSpan? RevertsAfter { get; set; }
        public int Writes { get; private set; }
        public double? CurrentChargePercent { get; set; }
        public double BatteryCapacitykWh => 20.4;
        public double MaximumExportRateW => 3680;

        public LivePowerReading? LivePower => null;
        public string? LockState { get; set; }

        public BatteryState GetHomeBatteryState()
        {
            if (_revertAt.HasValue && time.GetUtcNow() >= _revertAt.Value)
            {
                _state = _revertTo;
                _revertAt = null;
            }

            return _state;
        }

        public void SetHomeBatteryState(BatteryState desiredHomeBatteryState)
        {
            Writes++;
            _revertTo = GetHomeBatteryState();
            _state = desiredHomeBatteryState;
            _revertAt = RevertsAfter.HasValue ? time.GetUtcNow() + RevertsAfter.Value : null;
        }

        public void OnBatteryChargePercentChanged(Func<ValueChange<double?, NumericSensorEntity>, Task> action) { }
        public void OnBatteryUseModeChanged(Func<Task> action) { }
        public void OnLockStateChanged(Func<Task> action) { }
        public void SetMaxChargeCurrentHeadroom(int headroom) { }

        public Task<IReadOnlyList<NumericHistoryEntry>> GetTotalBatteryPowerChargeHistoryEntriesAsync(DateTime from, DateTime to) =>
            Task.FromResult<IReadOnlyList<NumericHistoryEntry>>([]);

        public Task<IReadOnlyList<HistoryEntry<BatteryState>>> GetBatteryStateHistoryEntriesAsync(DateTime from, DateTime to) =>
            Task.FromResult<IReadOnlyList<HistoryEntry<BatteryState>>>([]);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public int Count(LogLevel level, string containing) => Entries.Count(e => e.Level == level && e.Message.Contains(containing));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
