using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// Octopus Power Downs (owner, 2026-12-08): joining them, and the export trim tied to them. Everything here is faked: no test
/// calls Home Assistant, joins a session or writes to an inverter.
/// </summary>
internal static class PowerDownFixtures
{
    public static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    public const string PowerDownEntity = "event.octopus_energy_a_00000000_octoplus_power_down_events";
    public const string SavingEntity = "event.octopus_energy_a_00000000_octoplus_saving_session_events";

    public static DateTimeOffset Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    public static PowerDownSession Session(DateTimeOffset start, bool joined = false, string id = "1") =>
        new(id, start, start.AddHours(1), 144, joined);

    internal sealed class LondonTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => London;
    }
}

[TestClass]
public sealed class PowerDownJoinTests
{
    private static readonly DateTimeOffset Noon = PowerDownFixtures.Utc(12, 8, 12, 15);
    private static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);

    private sealed class Rig
    {
        public IHaContext Ha { get; } = Substitute.For<IHaContext, IConfirmedServiceCaller>();
        public FakeDeviceSettingsPersistenceService Settings { get; } = new();
        public PowerDownFixtures.LondonTime Time { get; } = new() { Now = Noon };
        public List<(string Service, string? Entity, string Code)> Calls { get; } = [];
        public bool Accept { get; set; } = true;
        private readonly Dictionary<string, EntityState> _states = [];
        private readonly string? _path;

        public PowerDownService Sut { get; private set; }

        public Rig(string? path = null)
        {
            _path = path;
            Ha.GetAllEntities().Returns(_ => _states.Keys.Select(id => new Entity(Ha, id)).ToList());
            Ha.GetState(Arg.Any<string>()).Returns(call => _states.GetValueOrDefault(call.Arg<string>()));
            ((IConfirmedServiceCaller)Ha).CallServiceConfirmedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ServiceTarget?>(), Arg.Any<object?>())
                .Returns(call =>
                {
                    ((string)call[0]).ShouldBe("octopus_energy");
                    string code = JsonSerializer.SerializeToElement(call[3]).GetProperty("event_code").GetString()!;
                    Calls.Add(((string)call[1], ((ServiceTarget?)call[2])?.EntityIds?.Single(), code));
                    return Task.FromResult(Accept);
                });
            Sut = Make();
        }

        public PowerDownService Make() => Sut = new PowerDownService(Ha, Settings, Time, Substitute.For<IScheduler>(),
            Substitute.For<IGracefulShutdownService>(), Substitute.For<ILogger<PowerDownService>>(), _path);

        public static object Offered(string id, DateTimeOffset start, string[]? regions = null) => new
        {
            id,
            code = $"EVENT_{id}",
            start = start.ToString("O"),
            end = start.AddHours(1).ToString("O"),
            octopoints_per_kwh = 144,
            target_regions = regions ?? [],
        };

        public static object Joined(string id, DateTimeOffset start) => new
        {
            id,
            start = start.ToString("O"),
            end = start.AddHours(1).ToString("O"),
            octopoints_per_kwh = (int?)null,
        };

        public void Entity(string entityId, object[]? available = null, object[]? joined = null, string region = "6")
        {
            string json = JsonSerializer.Serialize(new { account_region_id = region, available_events = available ?? [], joined_events = joined ?? [] });
            _states[entityId] = new EntityState { EntityId = entityId, State = "unknown", AttributesJson = JsonDocument.Parse(json).RootElement };
        }
    }

    [TestMethod]
    public async Task AnEventInBothEntities_IsJoinedOnce_ThroughPowerDown_AndNotAgainOnceListed()
    {
        Rig rig = new();
        rig.Entity(PowerDownFixtures.SavingEntity, [Rig.Offered("9283", Five, ["4", "6"])]);
        rig.Entity(PowerDownFixtures.PowerDownEntity, [Rig.Offered("9283", Five, ["4", "6"])]);

        await rig.Sut.CheckAsync();
        await rig.Sut.CheckAsync();

        rig.Calls.ShouldBe([("join_octoplus_power_down_session_event", PowerDownFixtures.PowerDownEntity, "EVENT_9283")]);
        rig.Sut.Sessions.Single().Joined.ShouldBeTrue("Home Assistant accepted it");
        rig.Sut.Records.Single().Confirmed.ShouldBeFalse("only joined_events confirms it");

        // The integration refreshes: it is listed as joined and no longer offered.
        rig.Entity(PowerDownFixtures.PowerDownEntity, joined: [Rig.Joined("9283", Five)]);
        rig.Entity(PowerDownFixtures.SavingEntity, joined: [Rig.Joined("9283", Five)]);
        rig.Time.Now = Noon.AddHours(2);
        await rig.Sut.CheckAsync();

        rig.Calls.Count.ShouldBe(1);
        rig.Sut.Records.Single().Confirmed.ShouldBeTrue();
        rig.Sut.Records.Single().PointsPerKwh.ShouldBe(144, "a joined entry without points keeps the offered ones");
    }

    [TestMethod]
    public async Task AnEventForAnotherRegion_IsNeitherJoinedNorRemembered()
    {
        Rig rig = new();
        rig.Entity(PowerDownFixtures.PowerDownEntity, [Rig.Offered("1", Five, ["4", "7"])]);

        await rig.Sut.CheckAsync();

        rig.Calls.ShouldBeEmpty();
        rig.Sut.Sessions.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task AHouseWithoutTheEntities_IsNotTouched()
    {
        Rig rig = new();

        await rig.Sut.CheckAsync();

        rig.Calls.ShouldBeEmpty();
        rig.Sut.Sessions.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow(null, 1)]
    [DataRow(true, 1)]
    [DataRow(false, 0)]
    public async Task ASavingSessionUnderItsOwnId_IsJoinedUnlessThatIsSwitchedOff(bool? setting, int expected)
    {
        Rig rig = new();
        rig.Settings.Settings = new DeviceSettingsDto { Battery = new BatterySettingsDto { PowerDownSavingSessions = setting } };
        rig.Entity(PowerDownFixtures.SavingEntity, [Rig.Offered("55", Five)]);

        await rig.Sut.CheckAsync();

        rig.Calls.Count.ShouldBe(expected);
        rig.Calls.ShouldAllBe(c => c.Service == "join_octoplus_saving_session_event");
    }

    [TestMethod]
    public async Task SwitchedOff_NothingIsJoined_AndNoSessionsAreGivenToThePlan_ButTheyAreStillRemembered()
    {
        Rig rig = new();
        rig.Settings.Settings = new DeviceSettingsDto { Battery = new BatterySettingsDto { PowerDownEnabled = false } };
        rig.Entity(PowerDownFixtures.PowerDownEntity, [Rig.Offered("1", Five)]);

        await rig.Sut.CheckAsync();

        rig.Calls.ShouldBeEmpty();
        rig.Sut.Sessions.ShouldBeEmpty();
        rig.Sut.Records.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task ARefusedJoin_IsTriedAgainAfterAWait_OnlyWhileTheSessionIsStillOffered()
    {
        Rig rig = new() { Accept = false };
        rig.Entity(PowerDownFixtures.PowerDownEntity, [Rig.Offered("1", Five)]);

        await rig.Sut.CheckAsync();
        rig.Time.Now = Noon.AddMinutes(1);
        await rig.Sut.CheckAsync();
        rig.Calls.Count.ShouldBe(1);

        rig.Time.Now = Noon.AddMinutes(3);
        await rig.Sut.CheckAsync();
        rig.Calls.Count.ShouldBe(2);
        rig.Sut.Sessions.Single().Joined.ShouldBeFalse();

        rig.Entity(PowerDownFixtures.PowerDownEntity);
        rig.Time.Now = Noon.AddHours(1);
        await rig.Sut.CheckAsync();
        rig.Calls.Count.ShouldBe(2);
    }

    [TestMethod]
    public async Task AnAcceptedJoinThatIsNeverListed_IsTriedAgain()
    {
        Rig rig = new();
        rig.Entity(PowerDownFixtures.PowerDownEntity, [Rig.Offered("1", Five)]);
        await rig.Sut.CheckAsync();

        rig.Time.Now = Noon + PowerDownService.ConfirmWithin + TimeSpan.FromMinutes(1);
        await rig.Sut.CheckAsync();

        rig.Calls.Count.ShouldBe(2);
    }

    [TestMethod]
    public async Task TheHistorySurvivesARestart_AndTheSessionIsNotJoinedTwice()
    {
        string path = Path.Combine(Path.GetTempPath(), $"power-downs-{Guid.NewGuid():N}.json");
        try
        {
            Rig rig = new(path);
            rig.Entity(PowerDownFixtures.PowerDownEntity, [Rig.Offered("1", Five)], [Rig.Joined("0", PowerDownFixtures.Utc(11, 30, 17))]);
            await rig.Sut.CheckAsync();

            PowerDownService restarted = rig.Make();
            restarted.Sessions.Select(s => s.Id).ShouldBe(["0", "1"]);
            await restarted.CheckAsync();

            rig.Calls.Count.ShouldBe(1);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

[TestClass]
public sealed class PowerDownRuleTests
{
    private static bool Trim(IReadOnlyList<PowerDownSession> sessions, DateTimeOffset at, params VppEvent[] events) =>
        PowerDownRules.TrimApplies(sessions, events, at, at.AddMinutes(30), PowerDownFixtures.London);

    [TestMethod]
    public void ASessionCountsForItsHalfHoursForThirtyDays_NotThirtyOne()
    {
        PowerDownSession[] sessions = [PowerDownFixtures.Session(PowerDownFixtures.Utc(11, 8, 17))];

        Trim(sessions, PowerDownFixtures.Utc(12, 8, 17)).ShouldBeTrue("30 days later");
        Trim(sessions, PowerDownFixtures.Utc(12, 8, 17, 30)).ShouldBeTrue("its second half hour");
        Trim(sessions, PowerDownFixtures.Utc(12, 9, 17)).ShouldBeFalse("31 days later");
        Trim(sessions, PowerDownFixtures.Utc(12, 8, 14)).ShouldBeFalse("another time of day");
        Trim(sessions, PowerDownFixtures.Utc(12, 8, 18)).ShouldBeFalse("the half hour after it ended");
    }

    [TestMethod]
    public void TimeOfDayIsTheLocalClock_AcrossTheEndOfBritishSummerTime()
    {
        // 20 October, 17:00 BST.
        PowerDownSession[] sessions = [PowerDownFixtures.Session(PowerDownFixtures.Utc(10, 20, 16))];

        Trim(sessions, PowerDownFixtures.Utc(11, 5, 17)).ShouldBeTrue("17:00 GMT is the same time of day");
        Trim(sessions, PowerDownFixtures.Utc(11, 5, 16)).ShouldBeFalse("16:00 GMT is not, though it is the same UTC hour");
    }

    [TestMethod]
    public void TheTrimTakes250WOffTheLimit_ItDoesNotCapTheExportAt250W()
    {
        PowerDownRules.TrimmedLimitW(3680).ShouldBe(3430);
        ExportTrim.Decide(wantTrim: true, valueW: 3680, maxW: 3680, record: null, PowerDownFixtures.Utc(12, 8, 17))
            .ShouldBe(new ExportTrimStep(ExportTrimKind.Trim, 3430));
        AutoPlanner.ExportCapKw(new AutoSlot(PowerDownFixtures.Utc(12, 8, 17), 0.5, 35.6, 12, 0, 0, false, false, new SlotRule.Free(),
            ExportTrimKw: PowerDownRules.PowerDownExportTrimW / 1000.0), new AutoBattery(20.4, 3, 5, 8, 3.68)).ShouldBe(3.43, 1e-9);
    }

    [TestMethod]
    public void NoTrimInAJoinedSession_OrAVppExportEvent()
    {
        DateTimeOffset today = PowerDownFixtures.Utc(12, 8, 17);
        PowerDownSession yesterday = PowerDownFixtures.Session(today.AddDays(-1));

        Trim([yesterday], today).ShouldBeTrue();
        Trim([yesterday, PowerDownFixtures.Session(today, joined: false, id: "2")], today).ShouldBeTrue("offered but not joined");
        Trim([yesterday, PowerDownFixtures.Session(today, joined: true, id: "2")], today).ShouldBeFalse();
        Trim([yesterday], today, new VppEvent(today, today.AddHours(1), VppEventDirection.Export, false)).ShouldBeFalse();
        Trim([yesterday], today, new VppEvent(today, today.AddHours(1), VppEventDirection.Export, true)).ShouldBeTrue("opted out");
        Trim([], today).ShouldBeFalse();
    }
}

[TestClass]
public sealed class PowerDownExportTests
{
    private const string Entity = "number.solax_inverter_export_control_user_limit";
    private static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);

    private sealed class FakeInverter : IExportLimitControl
    {
        public double? Value { get; set; } = 3680;
        public double? Max { get; set; } = 3680;
        public bool Accepts { get; set; } = true;
        public List<int> Writes { get; } = [];
        public string? ExportLimitEntityId => Entity;

        public ExportLimitReading ReadExportLimit(string entityId) => new(Value, Max);

        public Task<bool> SetExportLimitAsync(string entityId, int watts)
        {
            Writes.Add(watts);
            if (Accepts)
            {
                Value = watts;
            }

            return Task.FromResult(Accepts);
        }
    }

    private sealed class FakeSessions : IPowerDownSessions
    {
        public List<PowerDownSession> List { get; } = [PowerDownFixtures.Session(Five.AddDays(-1))];
        public IReadOnlyList<PowerDownSession> Sessions => List;
        public event Action? Changed { add { } remove { } }
    }

    private sealed class Rig : IDisposable
    {
        public FakeInverter Inverter { get; } = new();
        public FakeSessions Sessions { get; } = new();
        public IVppEventSource Vpp { get; } = Substitute.For<IVppEventSource>();
        public FakeDeviceSettingsPersistenceService Settings { get; } = new();
        public PowerDownFixtures.LondonTime Time { get; } = new() { Now = Five };
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"export-limit-{Guid.NewGuid():N}.json");
        public PowerDownExport Sut { get; private set; }

        public Rig()
        {
            Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([]);
            Sut = Make();
        }

        public PowerDownExport Make() => Sut = new PowerDownExport(Inverter, Sessions, Vpp, Settings, Time, Substitute.For<IScheduler>(),
            Substitute.For<IGracefulShutdownService>(), Substitute.For<ILogger<PowerDownExport>>(), Path);

        public Task At(DateTimeOffset now)
        {
            Time.Now = now;
            return Sut.EvaluateAsync();
        }

        public void Dispose() => File.Delete(Path);
    }

    [TestMethod]
    public async Task TrimsBy250W_AtATimeThatHadASession_AndPutsItBackWhenThatEnds()
    {
        using Rig rig = new();

        await rig.At(Five);
        await rig.At(Five.AddSeconds(30));
        await rig.At(Five.AddMinutes(30));

        rig.Inverter.Writes.ShouldBe([3430], "written only when the wanted value changes");
        rig.Sut.FullLimitW(3430).ShouldBe(3680, "everything else is still sized from the full limit");
        File.Exists(rig.Path).ShouldBeTrue();

        await rig.At(Five.AddHours(1));
        await rig.At(Five.AddHours(1).AddMinutes(1));

        rig.Inverter.Writes.ShouldBe([3430, 3680]);
        File.Exists(rig.Path).ShouldBeFalse("seen back at the full limit");
        rig.Sut.FullLimitW(3680).ShouldBe(3680);
    }

    [TestMethod]
    public async Task AtAnyOtherTime_NothingIsWritten()
    {
        using Rig rig = new();

        await rig.At(PowerDownFixtures.Utc(12, 8, 14));

        rig.Inverter.Writes.ShouldBeEmpty();
        File.Exists(rig.Path).ShouldBeFalse();
    }

    [TestMethod]
    public async Task AJoinedSession_ExportsAtTheFullLimit_FromAMinuteBeforeIt()
    {
        using Rig rig = new();
        rig.Sessions.List.Add(PowerDownFixtures.Session(Five.AddMinutes(30), joined: true, id: "2"));

        await rig.At(Five);
        await rig.At(Five.AddMinutes(29).AddSeconds(30));

        rig.Inverter.Writes.ShouldBe([3430, 3680]);
        rig.Sut.Running(Five.AddMinutes(45))!.Id.ShouldBe("2");
        rig.Sut.NextBoundaryAfter(Five).ShouldBe(Five.AddMinutes(30));
    }

    [TestMethod]
    public async Task AVppExportEvent_ExportsAtTheFullLimit()
    {
        using Rig rig = new();
        await rig.At(Five);

        rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>())
            .Returns([new VppEvent(Five.AddMinutes(10), Five.AddHours(1), VppEventDirection.Export, false)]);
        await rig.At(Five.AddMinutes(10));

        rig.Inverter.Writes.ShouldBe([3430, 3680]);
    }

    [TestMethod]
    [DataRow(false, null)]
    [DataRow(null, false)]
    public async Task SwitchedOff_ThePreviousTrimIsPutBackAtOnce(bool? enabled, bool? trim)
    {
        using Rig rig = new();
        await rig.At(Five);

        rig.Settings.Settings = new DeviceSettingsDto { Battery = new BatterySettingsDto { PowerDownEnabled = enabled, PowerDownExportTrim = trim } };
        await rig.At(Five.AddSeconds(5));

        rig.Inverter.Writes.ShouldBe([3430, 3680]);
        (await rig.Sut.GetPlanAsync(Five)).TrimKw.ShouldBe(0);
    }

    [TestMethod]
    public async Task AtStartUp_ATrimLeftBehindIsPutBackFirst()
    {
        using Rig rig = new();
        await rig.At(Five);

        rig.Make();
        await rig.At(Five.AddSeconds(10));

        rig.Inverter.Writes.ShouldBe([3430, 3680], "put back even though this time of day asks for a trim");

        // Once it is seen back, the rules apply again.
        await rig.At(Five.AddMinutes(2));
        await rig.At(Five.AddMinutes(3));
        rig.Inverter.Writes.ShouldBe([3430, 3680, 3430]);
    }

    [TestMethod]
    public async Task ARestoreThatDoesNotTake_IsKeptAndRetried()
    {
        using Rig rig = new();
        await rig.At(Five);
        rig.Inverter.Accepts = false;

        DateTimeOffset after = Five.AddHours(1);
        await rig.At(after);
        await rig.At(after.AddSeconds(30));
        await rig.At(after.AddSeconds(60));
        await rig.At(after.AddSeconds(120));
        rig.Inverter.Writes.ShouldBe([3430, 3680, 3680, 3680]);
        File.Exists(rig.Path).ShouldBeTrue();

        // Slower after three tries, but never given up.
        await rig.At(after.AddMinutes(4));
        rig.Inverter.Writes.Count.ShouldBe(4);
        await rig.At(after.AddMinutes(8));
        rig.Inverter.Writes.Count.ShouldBe(5);
    }

    [TestMethod]
    public async Task AnEntityThatWouldRefuseTheFullLimitBack_IsNeverTrimmed()
    {
        // This house on 2026-12-08: the number reads 3680 and accepts at most 2500.
        using Rig rig = new();
        rig.Inverter.Max = 2500;

        await rig.At(Five);

        rig.Inverter.Writes.ShouldBeEmpty();
        (await rig.Sut.GetPlanAsync(Five)).TrimKw.ShouldBe(0, "the plan must not assume a trim that cannot happen");
    }

    [TestMethod]
    public async Task ALimitSomeoneElseSet_IsLeftAlone()
    {
        using Rig rig = new();
        await rig.At(Five);

        rig.Inverter.Value = 2000;
        await rig.At(Five.AddHours(1));

        rig.Inverter.Writes.ShouldBe([3430]);
        File.Exists(rig.Path).ShouldBeFalse();
        rig.Sut.FullLimitW(2000).ShouldBe(2000);
    }

    [TestMethod]
    public async Task AnUnreadableLimit_WritesNothing()
    {
        using Rig rig = new();
        rig.Inverter.Value = null;

        await rig.At(Five);

        rig.Inverter.Writes.ShouldBeEmpty();
    }
}

[TestClass]
public sealed class PowerDownPlanTests
{
    private static readonly DateTimeOffset Noon = PowerDownFixtures.Utc(12, 8, 12);
    private static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);
    private static readonly Dictionary<DateOnly, double?[]> NoPast = [];
    private static readonly Dictionary<DateTime, double> NoHours = [];

    private static List<AutoSlot> Slots(PowerDownPlan powerDowns, params VppEvent[] events)
    {
        AutoPlanRequest request = new(Noon, 80, AutoAction.SelfUse, 15,
            [new PricePoint(PowerDownFixtures.Utc(12, 8, 0), 7.6, 12), new PricePoint(PowerDownFixtures.Utc(12, 8, 5, 30), 35.6, 12), new PricePoint(PowerDownFixtures.Utc(12, 8, 23, 30), 7.6, 12)],
            events, _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);
        return AutoPlanService.BuildSlotsWithCar(request, PowerDownFixtures.London, 2, NoPast, NoPast, NoHours, NoHours, [], null,
            powerDowns: powerDowns).Slots;
    }

    private static AutoSlot At(List<AutoSlot> slots, DateTimeOffset time) => slots.Single(s => s.Start == time);

    [TestMethod]
    public void ASlotIsTrimmed_OnlyAtARecentSessionsTime_WithNoJoinedSessionOrEvent()
    {
        PowerDownPlan yesterday = new([PowerDownFixtures.Session(Five.AddDays(-1))], 0.25);

        List<AutoSlot> slots = Slots(yesterday);
        At(slots, Five).ExportTrimKw.ShouldBe(0.25);
        At(slots, Five).PowerDown.ShouldBeNull();
        At(slots, PowerDownFixtures.Utc(12, 8, 14)).ExportTrimKw.ShouldBe(0);

        At(Slots(yesterday, new VppEvent(Five, Five.AddHours(1), VppEventDirection.Export, false)), Five).ExportTrimKw.ShouldBe(0);

        List<AutoSlot> joined = Slots(new PowerDownPlan([.. yesterday.Sessions, PowerDownFixtures.Session(Five, joined: true, id: "2")], 0.25));
        At(joined, Five).ExportTrimKw.ShouldBe(0);
        At(joined, Five).PowerDown!.PencePerKwh.ShouldBe(18);
        At(joined, Five.AddDays(1)).ExportTrimKw.ShouldBe(0.25, "tomorrow has no session yet");
    }

    [TestMethod]
    public void ThePlanExportsNoMoreThanTheSlotsCap()
    {
        List<AutoSlot> slots = Enumerable.Range(0, 6)
            .Select(i => new AutoSlot(Five.AddMinutes(30 * i), 0.5, 35.6, 60, 0, 0, false, false, new SlotRule.Free(),
                ExportTrimKw: i < 2 ? 0.25 : 0))
            .ToList();

        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 3, 5, 8, 3.68), 20, displayZone: PowerDownFixtures.London);

        plan.Slots[0].Action.ShouldBe(AutoAction.Export);
        plan.Slots[0].ExportKwh.ShouldBe(3.43 * 0.5, 1e-6);
        plan.Slots[0].Reason.ShouldContain("250 W under the limit");
        plan.Slots[2].ExportKwh.ShouldBe(3.68 * 0.5, 1e-6);
    }

    [TestMethod]
    public void NothingIsChargedFromTheGridInAJoinedSession_UnlessTheBatteryIsAtItsFloor()
    {
        PowerDownWindow window = new(Five, Five.AddHours(1), 18);

        // Cheap now and dear afterwards: without the session the plan would charge.
        List<AutoSlot> slots = Enumerable.Range(0, 12)
            .Select(i => new AutoSlot(Five.AddMinutes(30 * i), 0.5, i < 2 ? 7.6 : 35.6, 5, 0, 0.5, false, false, new SlotRule.Free(),
                PowerDown: i < 2 ? window : null))
            .ToList();
        AutoBattery battery = new(20.4, 3, 5, 8, 3.68);

        AutoPlan plan = AutoPlanner.Plan(slots, battery, 8, displayZone: PowerDownFixtures.London);
        plan.Slots.Take(2).ShouldAllBe(s => s.Action != AutoAction.Charge && s.Action != AutoAction.FeedIn);
        plan.Slots[0].Reason.ShouldStartWith("Power Down 17:00-18:00: ");

        AutoPlanner.Plan(slots, battery, 3, displayZone: PowerDownFixtures.London).Slots.Take(2).ShouldContain(s => s.Action == AutoAction.Charge);

        // And without the session it would have charged from 8 kWh too, so the rule is what stopped it above.
        AutoPlanner.Plan([.. slots.Select(s => s with { PowerDown = null })], battery, 8, displayZone: PowerDownFixtures.London)
            .Slots.Take(2).ShouldContain(s => s.Action == AutoAction.Charge);
    }

    [TestMethod]
    public void HighPoints_NeverSellEnergyTheEveningNeeds()
    {
        // 234 points a kWh (29p) on top of 12p would beat the 35.6p day rate if every exported kWh earned them. Only export past the house's
        // usual export at that time does, which the app cannot measure, so a battery that cannot cover the whole evening must not export in
        // the session and buy back at the peak.
        PowerDownWindow window = new(Five, Five.AddHours(1), PowerDownRules.PencePerKwh(234));
        List<AutoSlot> slots = Enumerable.Range(0, 20)
            .Select(i => new AutoSlot(Five.AddMinutes(30 * i), 0.5, i < 13 ? 35.6 : 7.6, 12, 0, 0.5, false, false, new SlotRule.Free(),
                PowerDown: i < 2 ? window : null))
            .ToList();

        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 3, 5, 8, 3.68), 7, displayZone: PowerDownFixtures.London);

        plan.Slots.Take(13).ShouldAllBe(s => s.Action != AutoAction.Export);
        plan.Slots.Take(2).Sum(s => s.ImportKwh).ShouldBe(0, 1e-6);
    }

    private static readonly AutoBattery VppBattery = new(20.4, 3, 5, 8, 3.68);

    /// <summary>17:00 to 18:00 a joined Power Down, 18:00 to 19:00 a VPP export event, the day rate until 23:30.</summary>
    private static List<AutoSlot> SessionThenEvent(bool session = true, bool overlap = false)
    {
        PowerDownWindow window = new(Five, Five.AddHours(1), 18);
        return Enumerable.Range(0, 20)
            .Select(i => new AutoSlot(Five.AddMinutes(30 * i), 0.5, i < 13 ? 35.6 : 7.6, 12, 0, 0.5, i is 2 or 3 || (overlap && i < 2), false,
                new SlotRule.Free(), PowerDown: session && i < 2 ? window : null))
            .ToList();
    }

    [TestMethod]
    public void ASessionNeverBlocksOrDelaysTheChargeAVppEventNeeds()
    {
        // 6 kWh with a 3 kWh floor is short of the 4.4 kWh and margin an hour's event takes, and the only time left to buy it is the session.
        AutoPlan without = AutoPlanner.Plan(SessionThenEvent(session: false), VppBattery, 6, displayZone: PowerDownFixtures.London);
        without.Slots[1].Action.ShouldBe(AutoAction.Charge, "bought as late as it can be, at 17:30");

        AutoPlan with = AutoPlanner.Plan(SessionThenEvent(), VppBattery, 6, displayZone: PowerDownFixtures.London);

        with.Slots.Select(s => s.Action).ShouldBe(without.Slots.Select(s => s.Action));
        with.Slots[1].Action.ShouldBe(AutoAction.Charge);
        with.Slots[1].Reason.ShouldContain("VPP");
    }

    [TestMethod]
    public void WithEnoughAlready_TheSessionBeforeAVppEventStillCounts()
    {
        AutoPlan plan = AutoPlanner.Plan(SessionThenEvent(), VppBattery, 18, displayZone: PowerDownFixtures.London);

        plan.Slots[0].Reason.ShouldStartWith("Power Down 17:00-18:00");
        plan.Slots.Take(2).ShouldAllBe(s => s.Action != AutoAction.Charge);
    }

    [TestMethod]
    [DataRow(6.0)]
    [DataRow(18.0)]
    public void InAVppEventItself_ASessionAddsNothingAndTakesNothingAway(double socKwh)
    {
        AutoPlan without = AutoPlanner.Plan(SessionThenEvent(session: false, overlap: true), VppBattery, socKwh, displayZone: PowerDownFixtures.London);
        AutoPlan with = AutoPlanner.Plan(SessionThenEvent(overlap: true), VppBattery, socKwh, displayZone: PowerDownFixtures.London);

        with.Slots.ShouldBe(without.Slots);
        with.CostPence.ShouldBe(without.CostPence);
    }

    [TestMethod]
    public void ASlotInAVppEvent_HasNoSessionAndNoTrim()
    {
        PowerDownPlan powerDowns = new([PowerDownFixtures.Session(Five.AddDays(-1)), PowerDownFixtures.Session(Five, joined: true, id: "2")], 0.25);

        AutoSlot slot = At(Slots(powerDowns, new VppEvent(Five, Five.AddHours(1), VppEventDirection.Export, false)), Five);

        slot.IsVppExport.ShouldBeTrue();
        slot.PowerDown.ShouldBeNull();
        slot.ExportTrimKw.ShouldBe(0);
    }

    [TestMethod]
    public void AJoinedSession_ExportsAtTheFullLimit_AndSaysSo()
    {
        PowerDownWindow window = new(Five, Five.AddHours(1), 18);
        List<AutoSlot> slots = Enumerable.Range(0, 20)
            .Select(i => new AutoSlot(Five.AddMinutes(30 * i), 0.5, i < 13 ? 35.6 : 7.6, 12, 0, 0.2, false, false, new SlotRule.Free(),
                PowerDown: i < 2 ? window : null))
            .ToList();

        AutoPlan plan = AutoPlanner.Plan(slots, new AutoBattery(20.4, 3, 5, 8, 3.68), 18, displayZone: PowerDownFixtures.London);

        plan.Slots[0].Action.ShouldBe(AutoAction.Export);
        plan.Slots[0].ExportKwh.ShouldBe(3.68 * 0.5, 1e-6);
        plan.Slots[0].Reason.ShouldBe("Power Down 17:00-18:00: exporting at the full 3.68 kW limit");
    }
}

[TestClass]
public sealed class PowerDownWiringTests
{
    [TestMethod]
    public void TheRegistrations_Resolve_FromWhatTheBatteryServicesAlreadyHave()
    {
        // EnergyApp takes both services, so a registration that cannot be resolved would stop the battery controller starting.
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IHaContext>());
        services.AddSingleton<IDeviceSettingsPersistenceService>(new FakeDeviceSettingsPersistenceService());
        services.AddSingleton(Substitute.For<IScheduler>());
        services.AddSingleton(Substitute.For<IGracefulShutdownService>());
        services.AddSingleton(Substitute.For<IVppEventSource>());
        services.AddSingleton<TimeProvider>(new PowerDownFixtures.LondonTime());
        services.AddSingleton(new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()));
        services.AddSingleton(Substitute.For<HomeAssistant.Services.Energy.Auto.IAutoPlanService>());
        services.AddSingleton(Substitute.For<HomeAssistant.Devices.CarChargers.ICarCharger>());
        services.AddScoped<SolaxInverter>();
        services.AddPowerDowns();

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using IServiceScope scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<PowerDownService>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<HappyHourService>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<IHappyHours>().ShouldBeSameAs(scope.ServiceProvider.GetRequiredService<HappyHourBookings>());
        scope.ServiceProvider.GetRequiredService<IPowerDownExport>().ShouldBeSameAs(scope.ServiceProvider.GetRequiredService<PowerDownExport>());
        scope.ServiceProvider.GetRequiredService<IExportLimitControl>().ShouldBeOfType<SolaxInverter>();
    }

    [TestMethod]
    public async Task TheInverter_ReadsTheLimitAndItsMaximum_AndSetsItWithNumberSetValue()
    {
        const string id = "number.solax_inverter_export_control_user_limit";
        IHaContext ha = Substitute.For<IHaContext, IConfirmedServiceCaller>();
        ha.GetState(id).Returns(new EntityState { EntityId = id, State = "3680", AttributesJson = JsonDocument.Parse("{\"min\":0,\"max\":2500,\"step\":100}").RootElement });
        List<string> calls = [];
        ((IConfirmedServiceCaller)ha).CallServiceConfirmedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ServiceTarget?>(), Arg.Any<object?>())
            .Returns(call =>
            {
                calls.Add($"{call[0]}.{call[1]} {((ServiceTarget?)call[2])?.EntityIds?.Single()} {JsonSerializer.Serialize(call[3])}");
                return Task.FromResult(true);
            });
        SolaxInverter inverter = new(ha, new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            new FakeDeviceSettingsPersistenceService(), Substitute.For<ILogger<SolaxInverter>>());

        inverter.ReadExportLimit(id).ShouldBe(new ExportLimitReading(3680, 2500));
        (await inverter.SetExportLimitAsync(id, 3430)).ShouldBeTrue();

        calls.ShouldBe([$"number.set_value {id} {{\"value\":3430}}"]);
    }
}

/// <summary>The controller during a joined Power Down.</summary>
[TestClass]
public sealed class PowerDownControlTests
{
    private static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);

    private static IPowerDownExport Joined()
    {
        IPowerDownExport powerDown = Substitute.For<IPowerDownExport>();
        powerDown.Running(Arg.Any<DateTimeOffset>()).Returns(PowerDownFixtures.Session(Five, joined: true));
        powerDown.FullLimitW(Arg.Any<double>()).Returns(3680);
        return powerDown;
    }

    private static async Task<string> ReasonAsync(CarLoopControlTests.Rig rig)
    {
        for (int i = 0; i < 100; i++)
        {
            lock (rig.Posted)
            {
                if (rig.Posted.Count > 0)
                {
                    return rig.Posted[^1].Reason;
                }
            }

            await Task.Delay(20);
        }

        return string.Empty;
    }

    [TestMethod]
    public async Task APlanThatWouldCharge_IsSelfUseInAJoinedSession()
    {
        CarLoopControlTests.Rig rig = new(Five, realPlans: false, Joined()) { Soc = 50 };
        rig.PlanSays(AutoAction.Charge);

        (await rig.PassAtAsync(Five)).ShouldBe(BatteryState.NormalTOU);
        rig.Sent.ShouldNotContain(BatteryState.ForceCharging);
        (await ReasonAsync(rig)).ShouldBe("Power Down 17:00-18:00: not charging from the grid");
    }

    [TestMethod]
    public async Task WithAVppEventAhead_TheSessionDoesNotStopThePlansCharge()
    {
        CarLoopControlTests.Rig rig = new(Five, realPlans: false, Joined()) { Soc = 30 };
        VppEvent evt = new(Five.AddHours(1), Five.AddHours(2), VppEventDirection.Export, false);
        rig.Vpp.NextEvent(Arg.Any<DateTimeOffset>()).Returns(evt);
        rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([evt]);
        rig.PlanSays(AutoAction.Charge);

        (await rig.PassAtAsync(Five.AddMinutes(30))).ShouldBe(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task InAVppEventThatOverlapsASession_TheEventDischarges_AndTheReasonIsTheEvents()
    {
        CarLoopControlTests.Rig rig = new(Five, realPlans: false, Joined()) { Soc = 80 };
        VppEvent evt = new(Five, Five.AddHours(1), VppEventDirection.Export, false);
        rig.Vpp.NextEvent(Arg.Any<DateTimeOffset>()).Returns(evt);
        rig.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([evt]);
        rig.PlanSays(AutoAction.SelfUse);

        (await rig.PassAtAsync(Five)).ShouldBe(BatteryState.ForceDischarging);
        (await ReasonAsync(rig)).ShouldNotContain("Power Down");
    }

    [TestMethod]
    public async Task AnExportInAJoinedSession_SaysItIsAtTheFullLimit()
    {
        CarLoopControlTests.Rig rig = new(Five, realPlans: false, Joined()) { Soc = 80 };
        rig.PlanSays(AutoAction.Export);

        (await rig.PassAtAsync(Five)).ShouldBe(BatteryState.ForceDischarging);
        (await ReasonAsync(rig)).ShouldBe("Power Down 17:00-18:00: exporting at the full 3.68 kW limit");
    }
}
