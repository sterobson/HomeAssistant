using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Functions.Services;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Overrides;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using Microsoft.Extensions.DependencyInjection;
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
/// The owner's quick battery overrides (2026-12-02): "Charge now for an hour", "Hold until 16:00", "Don't export today". Each
/// wins over the zones, Auto and a VPP export event, ends by itself, and can be cancelled at any time. Everything here uses
/// fakes: nothing writes to Home Assistant or an inverter.
/// </summary>
[TestClass]
public sealed class BatteryOverrideTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 2, 12, 10, 0, TimeSpan.Zero);

    private static DateTimeOffset At(int hour, int minute, int day = 2) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static UsageBoostDto Dto(string id, string kind, DateTimeOffset start, DateTimeOffset end, double? target = null, DateTimeOffset? created = null) => new()
    {
        Id = id,
        Kind = kind,
        Start = start.ToString("O"),
        End = end.ToString("O"),
        TargetPercent = target,
        Created = (created ?? start).ToString("O"),
    };

    // ===================================================================================================================
    // The pure model: reading, conflicts, boundaries
    // ===================================================================================================================

    [TestMethod]
    public void Current_SkipsWhatCannotBeReadOrHasEnded_AndKeepsTheRest()
    {
        List<UsageBoostDto> dtos =
        [
            Dto("over", "hold", At(9, 0), At(10, 0)),
            Dto("running", "charge", At(11, 0), At(13, 0), 80),
            Dto("later", "noExport", At(20, 0), At(23, 59)),
            Dto("unknown", "explode", At(14, 0), At(15, 0)),
            Dto("backwards", "hold", At(15, 0), At(14, 0)),
            Dto("bad target", "charge", At(14, 0), At(15, 0), 140),
            new UsageBoostDto { Id = "junk", Kind = "hold", Start = "x", End = "y" },
        ];

        List<BatteryOverride> current = BatteryOverrides.Current(dtos, Noon);

        current.Select(o => o.Id).ShouldBe(["running", "later"]);
        current[0].TargetPercent.ShouldBe(80);
        current[1].TargetPercent.ShouldBeNull();
    }

    [TestMethod]
    public void TheNewestOfTwoConflictingModes_Wins()
    {
        List<BatteryOverride> overrides = BatteryOverrides.Current(
        [
            Dto("old hold", "hold", At(12, 0), At(16, 0), created: At(11, 0)),
            Dto("new charge", "charge", At(12, 0), At(13, 0), created: At(12, 5)),
        ], Noon);

        BatteryOverrides.At(overrides, At(12, 30)).Mode!.Id.ShouldBe("new charge");
        // After the charge ends the older hold is back in force
        BatteryOverrides.At(overrides, At(13, 30)).Mode!.Id.ShouldBe("old hold");
    }

    [TestMethod]
    public void NoExport_GoesWithChargeAndHold_ButTheNewerOfItAndADischargeWins()
    {
        List<BatteryOverride> withHold = BatteryOverrides.Current(
        [
            Dto("hold", "hold", At(12, 0), At(16, 0), created: At(11, 0)),
            Dto("noexport", "noExport", At(12, 0), At(23, 0), created: At(11, 1)),
        ], Noon);
        BatteryOverrideEffect both = BatteryOverrides.At(withHold, At(13, 0));
        both.Mode!.Id.ShouldBe("hold");
        both.NoExport!.Id.ShouldBe("noexport");

        List<BatteryOverride> newerDischarge = BatteryOverrides.Current(
        [
            Dto("noexport", "noExport", At(12, 0), At(23, 0), created: At(11, 0)),
            Dto("discharge", "discharge", At(12, 0), At(14, 0), created: At(11, 30)),
        ], Noon);
        BatteryOverrideEffect discharge = BatteryOverrides.At(newerDischarge, At(13, 0));
        discharge.Mode!.Id.ShouldBe("discharge");
        discharge.NoExport.ShouldBeNull();

        List<BatteryOverride> newerNoExport = BatteryOverrides.Current(
        [
            Dto("discharge", "discharge", At(12, 0), At(14, 0), created: At(11, 0)),
            Dto("noexport", "noExport", At(12, 0), At(23, 0), created: At(11, 30)),
        ], Noon);
        BatteryOverrideEffect noExport = BatteryOverrides.At(newerNoExport, At(13, 0));
        noExport.Mode.ShouldBeNull();
        noExport.NoExport!.Id.ShouldBe("noexport");
    }

    [TestMethod]
    public void AnOverride_IsInForceFromItsStartUntilButNotIncludingItsEnd()
    {
        List<BatteryOverride> overrides = BatteryOverrides.Current([Dto("h", "hold", At(16, 0), At(17, 0))], Noon);

        BatteryOverrides.At(overrides, At(15, 59)).IsNone.ShouldBeTrue();
        BatteryOverrides.At(overrides, At(16, 0)).Mode!.Id.ShouldBe("h");
        BatteryOverrides.At(overrides, At(16, 59)).Mode!.Id.ShouldBe("h");
        BatteryOverrides.At(overrides, At(17, 0)).IsNone.ShouldBeTrue();
        BatteryOverrides.NextBoundaryAfter(overrides, Noon).ShouldBe(At(16, 0));
        BatteryOverrides.NextBoundaryAfter(overrides, At(16, 0)).ShouldBe(At(17, 0));
        BatteryOverrides.NextBoundaryAfter(overrides, At(17, 0)).ShouldBeNull();
    }

    [TestMethod]
    public void EditingARunningOverride_ChangesTheKey_SoTheStripGetsTheNewReason()
    {
        BatteryOverrideEffect before = BatteryOverrides.At(BatteryOverrides.Current([Dto("h", "hold", At(11, 0), At(16, 0))], Noon), Noon);
        BatteryOverrideEffect extended = BatteryOverrides.At(BatteryOverrides.Current([Dto("h", "hold", At(11, 0), At(17, 0))], Noon), Noon);
        BatteryOverrideEffect retargeted = BatteryOverrides.At(BatteryOverrides.Current([Dto("c", "charge", At(11, 0), At(16, 0), 80)], Noon), Noon);
        BatteryOverrideEffect retargetedAgain = BatteryOverrides.At(BatteryOverrides.Current([Dto("c", "charge", At(11, 0), At(16, 0), 90)], Noon), Noon);

        extended.Key.ShouldNotBe(before.Key);
        retargetedAgain.Key.ShouldNotBe(retargeted.Key);
        BatteryOverrideEffect.None.Key.ShouldNotBe(before.Key);
    }

    [TestMethod]
    public void TheReasons_SayWhatIsHappeningAndUntilWhen()
    {
        TimeZoneInfo zone = TimeZoneInfo.Utc;
        BatteryOverride charge = BatteryOverrides.Current([Dto("c", "charge", At(12, 0), At(13, 0))], Noon).Single();
        BatteryOverrides.Reason(charge, zone, Noon, live: true).ShouldBe("Charging now: your battery boost until 13:00");
        BatteryOverrides.Reason(charge, zone, Noon, live: false).ShouldBe("Charging: your battery boost until 13:00");

        BatteryOverride tomorrow = BatteryOverrides.Current([Dto("n", "noExport", At(12, 0), At(23, 0, day: 3))], Noon).Single();
        BatteryOverrides.Reason(tomorrow, zone, Noon, live: true).ShouldBe("No battery export: your battery boost until tomorrow 23:00");
        BatteryOverrides.Until(At(9, 30, day: 7), zone, Noon).ShouldBe("Mon 7 Dec 09:30");
    }

    // ===================================================================================================================
    // The Functions app drops finished ones
    // ===================================================================================================================

    [TestMethod]
    public void TheFunctionsApp_DropsOverridesAYearAfterTheyEnd_AndKeepsTheRest()
    {
        HomeAssistant.Functions.Models.DeviceSettingsDto settings = new()
        {
            Battery = new HomeAssistant.Functions.Models.BatterySettingsDto
            {
                BatteryCapacityKwh = 20.4,
                UsageBoosts =
                [
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "over", Kind = "hold", Start = "2025-12-01T08:00:00Z", End = "2025-12-01T10:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "running", Kind = "charge", Start = "2026-12-02T11:00:00Z", End = "2026-12-02T14:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "later", Kind = "noExport", Start = "2026-12-02T16:00:00Z", End = "2026-12-02T23:59:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "junk", Kind = "hold", Start = "x", End = "nope" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "just ended", Kind = "hold", Start = "2026-12-02T11:00:00Z", End = "2026-12-02T12:10:00Z" },
                ],
            },
        };

        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeTrue();

        // Ended a year ago and unreadable ones go; one that ended 50 minutes ago is kept as history
        settings.Battery!.UsageBoosts!.Select(o => o.Id).ShouldBe(["running", "later", "just ended"]);
        settings.Battery.BatteryCapacityKwh.ShouldBe(20.4);
        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeFalse();
    }

    [TestMethod]
    public void TheFunctionsApp_DropsExpiredBoostsOfEveryKind_FromTheOneList_AndKeepsOldOnesWithNoKind()
    {
        HomeAssistant.Functions.Models.DeviceSettingsDto none = new();
        UsageBoostRetention.DropExpired(none, Noon).ShouldBeFalse();
        UsageBoostRetention.DropExpired(new HomeAssistant.Functions.Models.DeviceSettingsDto { Battery = new HomeAssistant.Functions.Models.BatterySettingsDto { UsageBoosts = [] } }, Noon).ShouldBeFalse();

        HomeAssistant.Functions.Models.DeviceSettingsDto both = new()
        {
            Battery = new HomeAssistant.Functions.Models.BatterySettingsDto
            {
                UsageBoosts =
                [
                    // saved before there were kinds: no kind at all, still a usage boost
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "old over", Kwh = 2, Start = "2025-12-01T08:00:00Z", End = "2025-12-01T09:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "old running", Kwh = 2, Start = "2026-12-02T11:00:00Z", End = "2026-12-02T14:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "usage later", Kind = "usage", Kwh = 4, Start = "2026-12-02T16:00:00Z", End = "2026-12-02T18:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "hold over", Kind = "hold", Start = "2025-12-01T08:00:00Z", End = "2025-12-01T09:00:00Z" },
                    new HomeAssistant.Functions.Models.UsageBoostDto { Id = "charge running", Kind = "charge", TargetPercent = 80, Start = "2026-12-02T12:00:00Z", End = "2026-12-02T13:00:00Z" },
                ],
            },
        };

        UsageBoostRetention.DropExpired(both, Noon).ShouldBeTrue();

        both.Battery!.UsageBoosts!.Select(b => b.Id).ShouldBe(["old running", "usage later", "charge running"]);
    }

    // ===================================================================================================================
    // One list: the usage boost and the action boosts share it
    // ===================================================================================================================

    [TestMethod]
    public void AUsageBoostSavedBeforeThereWereKinds_IsStillAUsageBoost_AndNeverAnActionBoost()
    {
        UsageBoostDto old = new() { Id = "old", Kwh = 4, Start = At(16, 0).ToString("O"), End = At(18, 0).ToString("O") };

        UsageBoosts.Current([old], Noon).ShouldHaveSingleItem().Kwh.ShouldBe(4);
        BatteryOverrides.Current([old], Noon).ShouldBeEmpty();
    }

    [TestMethod]
    public void AnActionBoost_UsesNoEnergyOfItsOwn_AndIsNotAUsageBoost()
    {
        UsageBoostDto hold = Dto("h", "hold", At(16, 0), At(18, 0));
        // Even with an energy figure on it (a stray field), only the usage kind counts as usage
        UsageBoostDto strayKwh = Dto("c", "charge", At(16, 0), At(18, 0), 80);
        strayKwh.Kwh = 5;

        UsageBoosts.Current([hold, strayKwh], Noon).ShouldBeEmpty();
        BatteryOverrides.Current([hold, strayKwh], Noon).Select(o => o.Id).ShouldBe(["h", "c"]);
    }

    [TestMethod]
    public void UsageBoostsMayOverlapAnActionBoost_AndAddUpInItsSlots()
    {
        UsageBoostDto usage = new() { Id = "u", Kind = "usage", Kwh = 4, Start = At(16, 0).ToString("O"), End = At(18, 0).ToString("O") };
        UsageBoostDto hold = Dto("h", "hold", At(15, 0), At(19, 0));
        List<UsageBoostDto> list = [usage, hold];

        List<AutoSlot> slots = AutoPlanService.BuildSlots(Request(Noon), TimeZoneInfo.Utc, AutoPlanService.PlanDays, NoPast, NoPast, NoHours, NoHours, [], null,
            UsageBoosts.Current(list, Noon), new OverridePlan(BatteryOverrides.Current(list, Noon), 20));

        // The hold fixes the battery for the whole window, and the usage boost's 4 kWh is in the use of the slots it covers
        slots.Where(s => s.Start >= At(15, 0) && s.Start < At(19, 0)).ShouldAllBe(s => s.Rule is SlotRule.OwnerOverride);
        slots.Sum(s => s.BoostKwh).ShouldBe(4, 1e-9);
        AutoPlanner.Plan(slots, Battery, 10.2).Slots.Where(p => p.Start >= At(15, 0) && p.Start < At(19, 0)).ShouldAllBe(p => p.Action == AutoAction.Hold);
    }

    [TestMethod]
    public async Task ChangingOnlyAUsageBoost_StillReplansAtOnce_AndNeverChangesTheBatteryState()
    {
        Harness h = new(Noon);
        h.Zone(BatteryZoneAction.Auto, 20, "auto");
        h.Plans.GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>())
            .Returns(new AutoPlan([new PlannedSlot(Noon, 0.5, AutoAction.SelfUse, 10, 10, 0, 0.5, 0, 0, 0, 0, "x")], 0));
        h.Sut.Start();
        await h.PassAtAsync(Noon);

        h.Held.Battery!.UsageBoosts = [new UsageBoostDto { Id = "u", Kind = "usage", Kwh = 3, Start = At(16, 0).ToString("O"), End = At(17, 0).ToString("O") }];
        h.Plans.ClearReceivedCalls();
        h.Settings.SettingsUpdated += NSubstitute.Raise.Event<Func<Task>>();
        for (int i = 0; i < 100 && !h.Plans.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAutoPlanService.GetProjectionAsync)); i++)
        {
            await Task.Delay(20);
        }

        await h.Plans.Received().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
        h.Sent.ShouldBeEmpty();
    }

    [TestMethod]
    public void TheSharedDto_RoundTripsThroughTheFunctionsJsonOptions_NothingDropped()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new HomeAssistant.Shared.DeviceSettingsDto
        {
            Battery = new BatterySettingsDto { UsageBoosts = [Dto("a", "charge", At(12, 0), At(13, 0), 80, At(11, 0))] },
        }, HomeAssistant.Functions.JsonConfiguration.CreateOptions());

        HomeAssistant.Functions.Models.DeviceSettingsDto stored = System.Text.Json.JsonSerializer.Deserialize<HomeAssistant.Functions.Models.DeviceSettingsDto>(json, HomeAssistant.Functions.JsonConfiguration.CreateOptions())!;
        HomeAssistant.Functions.Models.UsageBoostDto item = stored.Battery!.UsageBoosts!.Single();
        item.Id.ShouldBe("a");
        item.Kind.ShouldBe("charge");
        item.TargetPercent.ShouldBe(80);
        item.Created.ShouldBe(At(11, 0).ToString("O"));

        // And back to the app's copy
        HomeAssistant.Shared.DeviceSettingsDto back = System.Text.Json.JsonSerializer.Deserialize<HomeAssistant.Shared.DeviceSettingsDto>(
            System.Text.Json.JsonSerializer.Serialize(stored, HomeAssistant.Functions.JsonConfiguration.CreateOptions()), HomeAssistant.Functions.JsonConfiguration.CreateOptions())!;
        BatteryOverrides.Current(back.Battery!.UsageBoosts, Noon).Single().Kind.ShouldBe(BatteryOverrideKind.Charge);
    }

    // ===================================================================================================================
    // The plan follows: override slots are fixed by instant
    // ===================================================================================================================

    private static readonly IReadOnlyDictionary<DateOnly, double?[]> NoPast = new Dictionary<DateOnly, double?[]>();
    private static readonly IReadOnlyDictionary<DateTime, double> NoHours = new Dictionary<DateTime, double>();
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);

    private static List<PricePoint> IogPrices(DateTimeOffset from, int days)
    {
        List<PricePoint> prices = [];
        for (int d = 0; d < days; d++)
        {
            DateTimeOffset day = new DateTimeOffset(from.Year, from.Month, from.Day, 0, 0, 0, TimeSpan.Zero).AddDays(d);
            prices.Add(new PricePoint(day, 7.6, 12));
            prices.Add(new PricePoint(day.AddHours(5.5), 35.6, 12));
            prices.Add(new PricePoint(day.AddHours(23.5), 7.6, 12));
        }

        return prices;
    }

    private static AutoPlanRequest Request(DateTimeOffset now, Func<DateTime, SlotRule>? rule = null, IReadOnlyList<VppEvent>? events = null, bool car = false) =>
        new(now, 50, AutoAction.SelfUse, 20, IogPrices(now, 9), events ?? [], rule ?? (_ => new SlotRule.Free()), car, 20.4, 3680, 5, 8);

    private static List<AutoSlot> Slots(AutoPlanRequest request, int days, params UsageBoostDto[] overrides) =>
        AutoPlanService.BuildSlots(request, TimeZoneInfo.Utc, days, NoPast, NoPast, NoHours, NoHours, [], null, null,
            new OverridePlan(BatteryOverrides.Current(overrides, request.Now), 20));

    [TestMethod]
    public void AHoldOverride_FixesTheSlotsItCovers_AndSlotsAreCutExactlyAtItsEdges()
    {
        // 12:37 to 14:07: neither edge is on a half hour
        List<AutoSlot> slots = Slots(Request(Noon), AutoPlanService.PlanDays, Dto("h", "hold", At(12, 37), At(14, 7)));

        slots.Any(s => s.Start == At(12, 37)).ShouldBeTrue();
        slots.Any(s => s.Start == At(14, 7)).ShouldBeTrue();
        foreach (AutoSlot slot in slots)
        {
            bool inside = slot.Start >= At(12, 37) && slot.Start < At(14, 7);
            (slot.Rule is SlotRule.OwnerOverride { Inner: SlotRule.HoldOnly }).ShouldBe(inside, $"slot {slot.Start:HH:mm}");
        }

        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 10.2);
        foreach (PlannedSlot planned in plan.Slots.Where(p => p.Start >= At(12, 37) && p.Start < At(14, 7)))
        {
            planned.Action.ShouldBe(AutoAction.Hold);
            planned.Reason.ShouldBe("Holding: your battery boost until 14:07");
        }
    }

    [TestMethod]
    public void AnOverride_OverAnImportZone_ReplacesTheZonesRule()
    {
        // The zone says charge to 80% all day; an owner's hold wins in its window, and the zone is back after it
        AutoPlanRequest request = Request(Noon, _ => new SlotRule.ChargeTo(20.4 * 0.8));
        List<AutoSlot> slots = Slots(request, AutoPlanService.PlanDays, Dto("h", "hold", At(13, 0), At(15, 0)));

        slots.Where(s => s.Start >= At(13, 0) && s.Start < At(15, 0)).ShouldAllBe(s => s.Rule is SlotRule.OwnerOverride);
        slots.Where(s => s.Start < At(13, 0) || s.Start >= At(15, 0)).ShouldAllBe(s => s.Rule is SlotRule.ChargeTo);
        AutoPlanner.Plan(slots, Battery, 10.2).Slots.Where(p => p.Start >= At(13, 0) && p.Start < At(15, 0)).ShouldAllBe(p => p.Action == AutoAction.Hold);
    }

    [TestMethod]
    public void AChargeOverride_OverAFreeAutoSlot_ChargesToItsTarget_ThenSelfUses()
    {
        List<AutoSlot> slots = Slots(Request(Noon), AutoPlanService.PlanDays, Dto("c", "charge", At(12, 0), At(18, 0), 70));

        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 10.2);
        List<PlannedSlot> inside = plan.Slots.Where(p => p.Start < At(18, 0)).ToList();
        inside[0].Action.ShouldBe(AutoAction.Charge);
        inside[0].Reason.ShouldBe("Charging: your battery boost until 18:00");
        // Like a charge zone, the plan can run a slot's charge past the level (the controller itself stops at it); never a second slot
        inside.Max(p => p.SocEndKwh).ShouldBeLessThanOrEqualTo(20.4 * 0.7 + 5 * 0.5 * 0.95 + 1e-6);
        inside.Max(p => p.SocEndKwh).ShouldBeGreaterThan(20.4 * 0.7 - 0.7);
        // Reached, it only covers the house, and the plan is free again afterwards
        inside[^1].Action.ShouldBe(AutoAction.SelfUse);
        slots.Where(s => s.Start >= At(18, 0)).ShouldAllBe(s => s.Rule is SlotRule.Free);
    }

    [TestMethod]
    public void AnOverride_DuringAVppExportEvent_WinsAndTheEventIsNotPlannedOrCounted()
    {
        VppEvent evt = new(At(13, 0), At(14, 0), VppEventDirection.Export, false);
        AutoPlanRequest request = Request(Noon, events: [evt]);

        List<AutoSlot> plain = Slots(request, AutoPlanService.ProjectionDays);
        plain.Where(s => s.Start >= At(13, 0) && s.Start < At(14, 0)).ShouldAllBe(s => s.IsVppExport);

        foreach (string kind in new[] { "hold", "charge", "noExport" })
        {
            List<AutoSlot> slots = Slots(request, AutoPlanService.ProjectionDays, Dto("o", kind, At(12, 30), At(14, 30)));
            List<AutoSlot> during = slots.Where(s => s.Start >= At(13, 0) && s.Start < At(14, 0)).ToList();
            during.ShouldAllBe(s => !s.IsVppExport, kind);

            AutoPlan plan = AutoPlanner.Plan(slots, Battery, 15);
            plan.Slots.Where(p => p.Start >= At(13, 0) && p.Start < At(14, 0)).ShouldAllBe(p => p.Action != AutoAction.Export && p.Action != AutoAction.FeedIn, kind);
            // The page's hourly point does not call it a VPP hour either
            ProjectionPoints.Hourly(new AutoProjection(slots, plan, Noon), 20.4).Single(p => p.At.StartsWith("2026-12-02T13")).Vpp.ShouldBeFalse(kind);
        }

        // A discharge override still exports into the event, and it still earns
        List<AutoSlot> discharge = Slots(request, AutoPlanService.ProjectionDays, Dto("d", "discharge", At(12, 30), At(14, 30), 30));
        discharge.Where(s => s.Start >= At(13, 0) && s.Start < At(14, 0)).ShouldAllBe(s => s.IsVppExport);
        AutoPlanner.Plan(discharge, Battery, 15).Slots.Where(p => p.Start >= At(13, 0) && p.Start < At(14, 0)).ShouldAllBe(p => p.Action == AutoAction.Export);
    }

    [TestMethod]
    public void ANoExportOverride_StopsEveryExport_ButLeavesTheRestToThePlan()
    {
        VppEvent evt = new(At(13, 0), At(14, 0), VppEventDirection.Export, false);
        // An export zone and a VPP event in the same window; no export beats both
        AutoPlanRequest request = Request(Noon, _ => new SlotRule.ExportTo(20.4 * 0.2), [evt]);
        List<AutoSlot> slots = Slots(request, AutoPlanService.PlanDays, Dto("n", "noExport", At(12, 0), At(23, 59)));

        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 15);
        plan.Slots.Where(p => p.Start < At(23, 59)).ShouldAllBe(p => p.Action != AutoAction.Export && p.Action != AutoAction.FeedIn);
    }

    [TestMethod]
    public void ACarCharging_DoesNotStopAChargeOverride_ButStillStopsADischarge()
    {
        AutoPlanRequest request = Request(Noon, car: true);

        List<AutoSlot> charge = Slots(request, AutoPlanService.PlanDays, Dto("c", "charge", At(12, 0), At(14, 0), 90));
        charge[0].CarCharging.ShouldBeTrue();
        AutoPlanner.Plan(charge, Battery, 10.2).Slots[0].Action.ShouldBe(AutoAction.Charge);

        List<AutoSlot> discharge = Slots(request, AutoPlanService.PlanDays, Dto("d", "discharge", At(12, 0), At(14, 0), 30));
        AutoPlanner.Plan(discharge, Battery, 10.2).Slots[0].Action.ShouldBe(AutoAction.Hold);
    }

    [TestMethod]
    public void AnOverrideAWeekAhead_IsInTheProjection_ButNotTheTwoDayPlan()
    {
        // 9 December is the last day of the projection from the 2nd
        UsageBoostDto later = Dto("h", "hold", At(16, 0, day: 8), At(17, 0, day: 8));

        Slots(Request(Noon), AutoPlanService.ProjectionDays, later).Count(s => s.Rule is SlotRule.OwnerOverride).ShouldBeGreaterThan(0);
        Slots(Request(Noon), AutoPlanService.PlanDays, later).Count(s => s.Rule is SlotRule.OwnerOverride).ShouldBe(0);
    }

    [TestMethod]
    public void AWhatIfWithNoExport_StillTakesTheExportOutOfADischargeOverride()
    {
        List<AutoSlot> slots = Slots(Request(Noon), AutoPlanService.PlanDays, Dto("d", "discharge", At(12, 0), At(14, 0), 30));
        slots[0].Rule.ShouldBeOfType<SlotRule.OwnerOverride>().Inner.ShouldBeOfType<SlotRule.ExportTo>();

        List<AutoSlot> noExport = new ProjectionScenario(1, 1, ExportAllowed: false).Apply(slots);

        noExport[0].Rule.ShouldBeOfType<SlotRule.OwnerOverride>().Inner.ShouldBeOfType<SlotRule.SelfUseOnly>();
    }

    // ===================================================================================================================
    // The real AutoPlanService reads the overrides from the settings: the live plan, the projection and the what-if
    // ===================================================================================================================

    private static AutoPlanService MakeService(DeviceSettingsDto held)
    {
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<System.Threading.CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns(_ => Task.FromResult(held));
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        return new AutoPlanService(sunlight, Substitute.For<IEnergyHistoryApiClient>(),
            new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<NetDaemon.HassModel.IHaContext>(), settings, new WebSynchronisationConfiguration(), time, Substitute.For<ILogger<AutoPlanService>>());
    }

    [TestMethod]
    public async Task TheLivePlan_TheProjection_AndTheWhatIf_AllFollowARunningHold_UntilItIsCancelled()
    {
        DeviceSettingsDto held = new() { Battery = new BatterySettingsDto { UsageBoosts = [Dto("h", "hold", At(11, 0), At(16, 0))] } };
        AutoPlanService service = MakeService(held);
        AutoPlanRequest request = Request(Noon);

        AutoPlan? plan = await service.GetPlanAsync(request, force: true);
        plan!.First!.Action.ShouldBe(AutoAction.Hold);
        plan.First.Reason.ShouldBe("Holding: your battery boost until 16:00");

        AutoProjection? projection = await service.GetProjectionAsync(request, force: true);
        projection!.Slots[0].Rule.ShouldBeOfType<SlotRule.OwnerOverride>();
        projection.Plan.First!.Action.ShouldBe(AutoAction.Hold);

        // The what-if re-plans from the same slots, so it holds too (and with export closed, nothing in the override changes)
        ScenarioOutcome whatIf = await service.GetScenarioProjectionAsync(new ProjectionScenario(1, 1, ExportAllowed: false));
        whatIf.Projection!.Plan.First!.Action.ShouldBe(AutoAction.Hold);

        // Cancelled: the very next forced re-plan has no override in it
        held.Battery!.UsageBoosts = [];
        AutoPlan? after = await service.GetPlanAsync(request, force: true);
        after!.First!.Action.ShouldNotBe(AutoAction.Hold);
        after.First.Reason.ShouldNotContain("battery boost");
        AutoProjection? afterProjection = await service.GetProjectionAsync(request, force: true);
        afterProjection!.Slots.ShouldAllBe(s => s.Rule is SlotRule.Free);
    }

    [TestMethod]
    public async Task AnUnreadableSettingsRead_MeansNoOverrides_NotAnException()
    {
        ISunlightForecast sunlight = Substitute.For<ISunlightForecast>();
        sunlight.GetAsync(Arg.Any<System.Threading.CancellationToken>()).Returns(Task.FromResult<IReadOnlyDictionary<DateTime, double>?>(null));
        IDeviceSettingsPersistenceService settings = Substitute.For<IDeviceSettingsPersistenceService>();
        settings.GetSettingsAsync().Returns<Task<DeviceSettingsDto?>>(_ => throw new InvalidOperationException("storage is down"));
        FakeTimeProvider time = new();
        time.SetSpecificDateTime(Noon);
        AutoPlanService service = new(sunlight, Substitute.For<IEnergyHistoryApiClient>(),
            new HistoryService(new HomeAssistantConfiguration(), Substitute.For<ILogger<HistoryService>>()),
            Substitute.For<NetDaemon.HassModel.IHaContext>(), settings, new WebSynchronisationConfiguration(), time, Substitute.For<ILogger<AutoPlanService>>());

        AutoPlan? plan = await service.GetPlanAsync(Request(Noon), force: true);

        plan.ShouldNotBeNull();
        plan.First!.Reason.ShouldNotContain("battery boost");
    }

    // ===================================================================================================================
    // The controller, with fakes
    // ===================================================================================================================

    private sealed class Harness
    {
        public FakeTimeProvider Time { get; } = new();
        public IHomeBattery Battery { get; } = Substitute.For<IHomeBattery>();
        public ICarCharger Car { get; } = Substitute.For<ICarCharger>();
        public IScheduler Scheduler { get; } = Substitute.For<IScheduler>();
        public IDeviceSettingsPersistenceService Settings { get; } = Substitute.For<IDeviceSettingsPersistenceService>();
        public IAutoPlanService Plans { get; } = Substitute.For<IAutoPlanService>();
        public IBatteryDecisionApiClient Decisions { get; } = Substitute.For<IBatteryDecisionApiClient>();
        public IVppEventSource Vpp { get; } = Substitute.For<IVppEventSource>();
        public DeviceSettingsDto Held { get; } = new() { Battery = new BatterySettingsDto { UsageBoosts = [] } };
        public List<BatteryState> Sent { get; } = [];
        public List<BatteryDecisionDto> Posted { get; } = [];
        public BatteryState Current { get; set; } = BatteryState.NormalTOU;
        public bool InverterObeys { get; set; } = true;
        public double Soc { get; set; } = 50;
        public double CarAmps { get; set; }
        public BatteryControlService Sut { get; }

        public Harness(DateTimeOffset now, Func<Harness, ICarChargerVppPause>? carPause = null)
        {
            ServiceCollection services = new();
            services.AddSingleton(Scheduler);
            services.AddSingleton(Battery);
            services.AddSingleton(Car);
            services.AddSingleton(Substitute.For<IElectricityMeter>());
            services.AddSingleton(Substitute.For<ILogger<BatteryControlService>>());
            services.AddSingleton(Substitute.For<IBatteryRulesPersistenceService>());
            services.AddSingleton(Substitute.For<IElectricityRatesReader>());
            services.AddSingleton(Settings);
            services.AddSingleton(Substitute.For<IGracefulShutdownService>());
            services.AddSingleton(Vpp);
            services.AddSingleton(Decisions);
            services.AddSingleton(Plans);
            services.AddSingleton(new WebSynchronisationConfiguration { HouseId = "TEST" });
            services.AddSingleton(Time);
            services.AddSingleton<TimeProvider>(Time);
            if (carPause != null)
            {
                services.AddSingleton(carPause(this));
            }

            services.AddSingleton<BatteryControlService>();
            ServiceProvider provider = services.BuildServiceProvider();
            Time.SetSpecificDateTime(now);

            Settings.GetSettingsAsync().Returns(_ => Task.FromResult(Held));
            Battery.CurrentChargePercent.Returns(_ => (double?)Soc);
            Battery.GetHomeBatteryState().Returns(_ => Current);
            Battery.BatteryCapacitykWh.Returns(20.4);
            Battery.MaximumExportRateW.Returns(3680);
            Battery.When(b => b.SetHomeBatteryState(Arg.Any<BatteryState>())).Do(call =>
            {
                Sent.Add(call.Arg<BatteryState>());
                if (InverterObeys)
                {
                    Current = call.Arg<BatteryState>();
                }
            });
            Car.ChargerCurrent.Returns(_ => (double?)CarAmps);
            Decisions.PostPlanAsync(Arg.Any<string>(), Arg.Any<BatteryPlanDto>()).Returns(true);
            Decisions.PostDecisionsAsync(Arg.Any<string>(), Arg.Any<List<BatteryDecisionDto>>()).Returns(call =>
            {
                lock (Posted)
                {
                    Posted.AddRange(call.Arg<List<BatteryDecisionDto>>());
                }

                return true;
            });
            AutoProjection projection = new([], new AutoPlan([], 0), now);
            Plans.GetProjectionAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>()).Returns(projection);
            Plans.LatestProjection.Returns(projection);

            Sut = provider.GetRequiredService<BatteryControlService>();
            Sut.MarkAsInitialized();
        }

        public void SetOverrides(params UsageBoostDto[] overrides) => Held.Battery!.UsageBoosts = [.. overrides];

        public void Zone(BatteryZoneAction action, int target, string id = "zone") => Sut.SetCurrentRules(new BatteryZoneRules
        {
            Rules =
            [
                new BatteryZoneRule
                {
                    Id = id,
                    StartTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 0 },
                    EndTime = new TimeDefinition { Type = TimeDefinitionType.FixedTime, FixedTimeMinutes = 1440 },
                    Action = action,
                    TargetPercent = target,
                },
            ],
        });

        public async Task<BatteryState> PassAtAsync(DateTimeOffset at, string trigger = "test")
        {
            Time.SetSpecificDateTime(at);
            await Sut.SetBatteryState(trigger);
            return Current;
        }

        public async Task<List<BatteryDecisionDto>> WaitForDecisionsAsync(int count)
        {
            for (int i = 0; i < 100; i++)
            {
                lock (Posted)
                {
                    if (Posted.Count >= count)
                    {
                        return [.. Posted];
                    }
                }

                await Task.Delay(20);
            }

            lock (Posted)
            {
                return [.. Posted];
            }
        }
    }

    // ----- Every kind starts and ends on time -----

    [TestMethod]
    [DataRow("charge", BatteryState.ForceCharging, 50.0, BatteryState.NormalTOU, "Charging now: your battery boost until 13:00")]
    [DataRow("hold", BatteryState.Stopped, 50.0, BatteryState.NormalTOU, "Holding now: your battery boost until 13:00")]
    [DataRow("discharge", BatteryState.ForceDischarging, 50.0, BatteryState.NormalTOU, "Discharging now: your battery boost until 13:00")]
    public async Task EveryModeKind_StartsAtItsStart_AndEndsAtItsEnd(string kind, BatteryState during, double soc, BatteryState after, string reason)
    {
        Harness h = new(At(11, 59));
        h.Soc = soc;
        h.SetOverrides(Dto("o", kind, At(12, 0), At(13, 0)));
        h.Sut.Start();

        (await h.PassAtAsync(At(11, 59))).ShouldBe(BatteryState.NormalTOU);
        (await h.PassAtAsync(At(12, 0))).ShouldBe(during);
        (await h.PassAtAsync(At(12, 59))).ShouldBe(during);
        (await h.PassAtAsync(At(13, 0))).ShouldBe(after);

        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(2);
        decisions.Select(d => d.Cause).ShouldBe(["boost", "default"]);
        decisions[0].Reason.ShouldBe(reason);
        decisions[0].State.ShouldBe(during.ToString());
        decisions[1].State.ShouldBe(after.ToString());
    }

    [TestMethod]
    public async Task NoExport_StartsAtItsStart_AndEndsAtItsEnd_OverAnExportZone()
    {
        Harness h = new(At(11, 59));
        h.Zone(BatteryZoneAction.Export, 20);
        h.SetOverrides(Dto("o", "noExport", At(12, 0), At(13, 0)));
        h.Sut.Start();

        (await h.PassAtAsync(At(11, 59))).ShouldBe(BatteryState.ForceDischarging);
        (await h.PassAtAsync(At(12, 0))).ShouldBe(BatteryState.NormalTOU);
        (await h.PassAtAsync(At(12, 59))).ShouldBe(BatteryState.NormalTOU);
        (await h.PassAtAsync(At(13, 0))).ShouldBe(BatteryState.ForceDischarging);

        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(3);
        decisions.Select(d => d.Cause).ShouldBe(["zone", "boost", "zone"]);
        decisions[1].Reason.ShouldBe("No battery export: your battery boost until 13:00");
    }

    [TestMethod]
    public async Task AChargeOverride_WithATarget_StopsAtItsLevel_AndIsNotStartedAgainWithinTheHysteresis()
    {
        Harness h = new(Noon);
        h.Soc = 70;
        h.SetOverrides(Dto("c", "charge", At(12, 0), At(18, 0), 80));
        h.Sut.Start();

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceCharging);
        h.Soc = 79;
        (await h.PassAtAsync(Noon.AddMinutes(20))).ShouldBe(BatteryState.ForceCharging);
        h.Soc = 80;
        (await h.PassAtAsync(Noon.AddMinutes(40))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 79;
        (await h.PassAtAsync(Noon.AddMinutes(60))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 78;
        (await h.PassAtAsync(Noon.AddMinutes(80))).ShouldBe(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task ADischargeOverride_StopsAtItsFloor_AndTheDefaultFloorIsTheInvertersMinimum()
    {
        Harness h = new(Noon);
        h.Held.Battery!.MinDischargePercent = 30;
        h.Soc = 40;
        h.SetOverrides(Dto("d", "discharge", At(12, 0), At(18, 0)));
        h.Sut.Start();

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceDischarging);
        h.Soc = 30;
        (await h.PassAtAsync(Noon.AddMinutes(20))).ShouldBe(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task ARunningOverride_AtStartup_IsFollowedFromTheFirstPass()
    {
        Harness h = new(Noon);
        h.SetOverrides(Dto("h", "hold", At(11, 0), At(16, 0)));

        (await h.PassAtAsync(Noon, "app startup")).ShouldBe(BatteryState.Stopped);
        (await h.WaitForDecisionsAsync(1)).Single().Cause.ShouldBe("boost");
    }

    [TestMethod]
    public async Task EditingARunningOverride_RecordsANewDecisionWithTheNewEndTime()
    {
        Harness h = new(Noon);
        h.SetOverrides(Dto("h", "hold", At(11, 0), At(16, 0)));
        h.Sut.Start();

        await h.PassAtAsync(Noon);
        h.SetOverrides(Dto("h", "hold", At(11, 0), At(17, 0)));
        h.Settings.SettingsUpdated += NSubstitute.Raise.Event<Func<Task>>();

        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(2);
        decisions.Select(d => d.Reason).ShouldBe(["Holding now: your battery boost until 16:00", "Holding now: your battery boost until 17:00"]);
        h.Sent.ShouldBe([BatteryState.Stopped]);
    }

    [TestMethod]
    public async Task AChargeOverride_WithNoChargeReading_NeverStartsBlind_ButKeepsOneThatIsRunning()
    {
        Harness h = new(Noon);
        h.SetOverrides(Dto("c", "charge", At(12, 0), At(16, 0)));
        h.Battery.CurrentChargePercent.Returns(_ => (double?)null);

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.NormalTOU);

        h.Current = BatteryState.ForceCharging;
        (await h.PassAtAsync(Noon.AddMinutes(5))).ShouldBe(BatteryState.ForceCharging);
    }

    // ----- Wake-ups: the controller asks to be woken at each start and end -----

    private static List<TimeSpan> ScheduledDelays(Harness h) => h.Scheduler.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == "Schedule")
        .SelectMany(c => c.GetArguments().OfType<TimeSpan>())
        .ToList();

    [TestMethod]
    public async Task TheController_AsksToBeWokenAtAnOverridesStart_ThenItsEnd()
    {
        Harness h = new(At(11, 0));
        h.SetOverrides(Dto("h", "hold", At(12, 0), At(13, 0)));

        await h.PassAtAsync(At(11, 0));
        ScheduledDelays(h).ShouldContain(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));

        h.Scheduler.ClearReceivedCalls();
        await h.PassAtAsync(At(12, 0, day: 2).AddSeconds(1));
        ScheduledDelays(h).ShouldContain(TimeSpan.FromHours(1) - TimeSpan.FromSeconds(1) + TimeSpan.FromSeconds(1));
    }

    // ----- Cancelling hands control straight back -----

    [TestMethod]
    public async Task CancellingARunningOverride_HandsControlBackAtOnce_AndRemakesBothPlans()
    {
        Harness h = new(Noon);
        // An Auto zone all day, with a plan that would discharge: the hold beats it, and cancelling gives it back
        h.Zone(BatteryZoneAction.Auto, 20, "auto");
        h.Plans.GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>())
            .Returns(new AutoPlan([new PlannedSlot(Noon, 0.5, AutoAction.Export, 10, 9, 0, 0.5, 0, 1, 0, 0, "x")], 0));
        h.SetOverrides(Dto("h", "hold", At(11, 0), At(16, 0)));
        h.Sut.Start();

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.Stopped);

        // The owner cancels it: settings change, with nothing left
        h.SetOverrides();
        h.Plans.ClearReceivedCalls();
        h.Settings.SettingsUpdated += NSubstitute.Raise.Event<Func<Task>>();
        for (int i = 0; i < 100 && h.Current == BatteryState.Stopped; i++)
        {
            await Task.Delay(20);
        }

        h.Current.ShouldBe(BatteryState.ForceDischarging);
        await h.Plans.Received().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
        await h.Plans.Received().GetProjectionAsync(Arg.Any<AutoPlanRequest>(), true);
        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(2);
        decisions.Select(d => d.Cause).ShouldBe(["boost", "auto"]);
    }

    [TestMethod]
    public async Task CancellingAnOverrideThatChangedNothing_StillTellsTheStripItIsOver()
    {
        Harness h = new(Noon);
        h.SetOverrides(Dto("n", "noExport", At(11, 0), At(23, 59)));
        h.Sut.Start();

        await h.PassAtAsync(Noon);
        h.Sent.ShouldBeEmpty();

        h.SetOverrides();
        h.Settings.SettingsUpdated += NSubstitute.Raise.Event<Func<Task>>();
        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(2);

        // Nothing was ever sent to the inverter, but both changes are on the strip
        h.Sent.ShouldBeEmpty();
        decisions.Select(d => d.Cause).ShouldBe(["boost", "default"]);
    }

    [TestMethod]
    public async Task AnUnrelatedSettingsChange_DoesNotReplan()
    {
        Harness h = new(Noon);
        h.SetOverrides(Dto("h", "hold", At(11, 0), At(16, 0)));
        h.Sut.Start();
        await h.PassAtAsync(Noon);

        h.Plans.ClearReceivedCalls();
        h.Held.Battery!.BatteryCapacityKwh = 20.4;
        h.Settings.SettingsUpdated += NSubstitute.Raise.Event<Func<Task>>();
        await Task.Delay(200);

        h.Plans.ReceivedCalls().ShouldBeEmpty();
    }

    // ----- An override over a zone, and over Auto -----

    [TestMethod]
    public async Task AnOverride_BeatsAnExportZone_AndAnImportZone()
    {
        Harness exporting = new(Noon);
        exporting.Zone(BatteryZoneAction.Export, 20);
        exporting.SetOverrides(Dto("h", "hold", At(12, 0), At(16, 0)));
        (await exporting.PassAtAsync(Noon)).ShouldBe(BatteryState.Stopped);

        Harness importing = new(Noon);
        importing.Zone(BatteryZoneAction.Import, 90);
        importing.SetOverrides(Dto("h", "discharge", At(12, 0), At(16, 0), 20));
        (await importing.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task AnOverride_BeatsTheAutoPlan()
    {
        Harness h = new(Noon);
        h.Zone(BatteryZoneAction.Auto, 20, "auto");
        h.Plans.GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>())
            .Returns(new AutoPlan([new PlannedSlot(Noon, 0.5, AutoAction.FeedIn, 10, 10, 0, 0.5, 0, 1, 0, 0, "x")], 0));
        // Feed-in priority is only sent while the battery is full and the sun is well above the house (FeedInGate).
        h.Soc = 100;
        h.Battery.LivePower.Returns(new LivePowerReading(3000, 0, 0, 1000));
        h.Sut.Start();

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.FeedInPriority);

        h.SetOverrides(Dto("n", "noExport", At(12, 0), At(16, 0)));
        h.Settings.SettingsUpdated += NSubstitute.Raise.Event<Func<Task>>();
        for (int i = 0; i < 100 && h.Current == BatteryState.FeedInPriority; i++)
        {
            await Task.Delay(20);
        }

        h.Current.ShouldBe(BatteryState.NormalTOU);
    }

    // ----- Feed-in priority is only sent while it cannot import (owner, 2026-12-03) -----

    private static Harness HarnessWhereThePlanWantsFeedIn(double soc, LivePowerReading? live)
    {
        Harness h = new(Noon);
        h.Zone(BatteryZoneAction.Auto, 20, "auto");
        h.Plans.GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>())
            .Returns(new AutoPlan([new PlannedSlot(Noon, 0.5, AutoAction.FeedIn, 10, 10, 0, 0.5, 0, 1, 0, 0, "Sending solar to the grid first")], 0));
        h.Soc = soc;
        h.Battery.LivePower.Returns(live);
        h.Sut.Start();
        return h;
    }

    [TestMethod]
    public async Task FeedIn_IsNotSentBelowTheBatterysUpperLimit_WhereTheInverterGridCharges()
    {
        // 2026-12-03, 08:47: the plan asked for it at 86% and the inverter bought 3.3 kWh at 35.6p.
        Harness h = HarnessWhereThePlanWantsFeedIn(86, new LivePowerReading(3000, 0, 0, 1000));

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task FeedIn_IsNotSentWhenTheLiveReadingsAreUnknown()
    {
        Harness h = HarnessWhereThePlanWantsFeedIn(100, null);

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task FeedIn_IsNotSentWhenTheSunIsNotWellAboveTheHouse()
    {
        // Sun 1,100 W, house 1,100 + 1,300 import - 0 = 2,400 W: the shape of 10:40 on 2026-12-03.
        Harness h = HarnessWhereThePlanWantsFeedIn(99, new LivePowerReading(1100, 0, 1300, 0));

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task FeedIn_IsLeftForSelfUseWhenTheHouseStartsImporting_AndNotEnteredAgainForAWhile()
    {
        Harness h = HarnessWhereThePlanWantsFeedIn(100, new LivePowerReading(3000, 0, 0, 1000));
        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.FeedInPriority);

        // A load the sun cannot cover: 3,000 W of sun, 4,000 W of house, 1,000 W imported.
        h.Battery.LivePower.Returns(new LivePowerReading(3000, 0, 1000, 0));
        (await h.PassAtAsync(Noon.AddMinutes(1))).ShouldBe(BatteryState.NormalTOU);

        // The sun is well above the house again, but it was only just left: wait.
        h.Battery.LivePower.Returns(new LivePowerReading(3000, 0, 0, 1000));
        (await h.PassAtAsync(Noon.AddMinutes(3))).ShouldBe(BatteryState.NormalTOU);
        (await h.PassAtAsync(Noon.AddMinutes(7))).ShouldBe(BatteryState.FeedInPriority);
    }

    [TestMethod]
    public async Task FeedIn_ARefusalIsRecordedWithItsReason_WhenItChangesTheState()
    {
        Harness h = HarnessWhereThePlanWantsFeedIn(100, new LivePowerReading(3000, 0, 0, 1000));
        await h.PassAtAsync(Noon);
        h.Battery.LivePower.Returns(new LivePowerReading(3000, 0, 1000, 0));
        await h.PassAtAsync(Noon.AddMinutes(1));

        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(2);
        decisions[^1].State.ShouldBe("NormalTOU");
        decisions[^1].Reason.ShouldStartWith("Self-use instead of feed-in first: the house is importing 1000 W");
        decisions[0].State.ShouldBe("FeedInPriority");
    }

    // ----- An override during a VPP event -----

    private static void AnExportEventNow(Harness h)
    {
        VppEvent evt = new(At(12, 0), At(13, 0), VppEventDirection.Export, false);
        h.Vpp.NextEvent(Arg.Any<DateTimeOffset>()).Returns(evt);
        h.Vpp.EventsBetween(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>()).Returns([evt]);
        h.Soc = 80;
    }

    [TestMethod]
    public async Task WithoutAnOverride_AnExportEventDischarges()
    {
        Harness h = new(Noon);
        AnExportEventNow(h);

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceDischarging);
        (await h.WaitForDecisionsAsync(1)).Single().Cause.ShouldBe("vpp");
    }

    [TestMethod]
    [DataRow("hold", BatteryState.Stopped)]
    [DataRow("charge", BatteryState.ForceCharging)]
    [DataRow("noExport", BatteryState.NormalTOU)]
    public async Task AnOverride_DuringAnExportEvent_Wins_AndTheDecisionSaysWhatItReplaced(string kind, BatteryState expected)
    {
        Harness h = new(Noon);
        AnExportEventNow(h);
        h.SetOverrides(Dto("o", kind, At(11, 0), At(16, 0)));

        (await h.PassAtAsync(Noon)).ShouldBe(expected);

        BatteryDecisionDto decision = (await h.WaitForDecisionsAsync(1)).Single();
        decision.Cause.ShouldBe("boost");
        decision.Reason.ShouldEndWith("(instead of the VPP export event at 12:00)");
    }

    [TestMethod]
    public async Task ADischargeOverride_DuringAnExportEvent_StillDischarges_ToItsOwnFloor()
    {
        Harness h = new(Noon);
        AnExportEventNow(h);
        h.SetOverrides(Dto("d", "discharge", At(11, 0), At(16, 0), 50));

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceDischarging);
        h.Soc = 50;
        (await h.PassAtAsync(Noon.AddMinutes(10))).ShouldBe(BatteryState.NormalTOU);
    }

    // ----- The car charger is locked for an export event -----

    private static (Harness H, FakeCarCharger Charger) HarnessWithTheCarPause(bool pauseOn = true)
    {
        FakeCarCharger charger = new();
        charger.Dispatches.Add((At(11, 30), At(14, 0)));
        Harness h = new(Noon, self => new CarChargerVppPause(charger, self.Settings, self.Time, Substitute.For<ILogger<CarChargerVppPause>>(), null));
        h.Held.CarCharger = new CarChargerSettingsDto { PauseForVpp = pauseOn };
        // The car draws current until the charger is locked (what the lock does to a running charge is unproven: this is the owner's intent).
        h.Car.ChargerCurrent.Returns(_ => (double?)(charger.IsLocked == true ? 0 : 27));
        AnExportEventNow(h);
        return (h, charger);
    }

    [TestMethod]
    public async Task AnExportEvent_LocksTheCharger_AndTheDecisionSaysSo()
    {
        (Harness h, FakeCarCharger charger) = HarnessWithTheCarPause();

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceDischarging);

        charger.LockCommands.ShouldBe([true]);
        charger.Commands.ShouldBeEmpty();
        BatteryDecisionDto decision = (await h.WaitForDecisionsAsync(1)).Single();
        decision.Cause.ShouldBe("vpp");
        decision.Reason.ShouldEndWith("(the car's charging is paused for the event)");
    }

    [TestMethod]
    [DataRow("hold")]
    [DataRow("charge")]
    [DataRow("noExport")]
    public async Task ABoost_OverAnExportEvent_MeansTheChargerIsNotLocked(string kind)
    {
        (Harness h, FakeCarCharger charger) = HarnessWithTheCarPause();
        h.SetOverrides(Dto("o", kind, At(11, 0), At(16, 0)));

        await h.PassAtAsync(Noon);

        charger.LockCommands.ShouldBeEmpty();
        charger.IsLocked.ShouldBe(false);
    }

    [TestMethod]
    public async Task ABoost_StartedDuringTheLock_UnlocksTheCharger()
    {
        (Harness h, FakeCarCharger charger) = HarnessWithTheCarPause();
        await h.PassAtAsync(Noon);
        charger.LockCommands.ShouldBe([true]);

        h.SetOverrides(Dto("o", "hold", At(11, 0), At(16, 0)));
        await h.PassAtAsync(Noon.AddMinutes(5));

        charger.LockCommands.ShouldBe([true, false]);
        charger.IsLocked.ShouldBe(false);
    }

    [TestMethod]
    public async Task WithThePauseSwitchedOff_AnExportEventLeavesTheChargerAlone()
    {
        (Harness h, FakeCarCharger charger) = HarnessWithTheCarPause(pauseOn: false);

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceDischarging);

        charger.LockCommands.ShouldBeEmpty();
        (await h.WaitForDecisionsAsync(1)).Single().Reason.ShouldNotContain("paused");
    }

    [TestMethod]
    public async Task TheLock_IsLiftedByThePassAtTheEndOfTheEvent_EvenWhenNothingElseChanges()
    {
        (Harness h, FakeCarCharger charger) = HarnessWithTheCarPause();
        charger.Dispatches.Clear();
        charger.Dispatches.Add((At(11, 30), At(14, 0)));
        await h.PassAtAsync(Noon);
        h.Soc = 21;

        await h.PassAtAsync(At(13, 0, 2));

        charger.LockCommands.ShouldBe([true, false]);
    }

    // ----- The car-charging stop -----

    [TestMethod]
    public async Task TheCarChargingStop_YieldsToAChargeOverride_ButNotOnceItIsAtItsLevel()
    {
        Harness stopped = new(Noon);
        stopped.CarAmps = 16;
        (await stopped.PassAtAsync(Noon)).ShouldBe(BatteryState.Stopped);

        Harness charging = new(Noon);
        charging.CarAmps = 16;
        charging.SetOverrides(Dto("c", "charge", At(12, 0), At(16, 0), 80));
        (await charging.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceCharging);

        charging.Soc = 80;
        (await charging.PassAtAsync(Noon.AddMinutes(10))).ShouldBe(BatteryState.Stopped);
    }

    [TestMethod]
    public async Task TheCarChargingStop_StillHolds_UnderNoExportAndDischarge()
    {
        Harness noExport = new(Noon);
        noExport.CarAmps = 16;
        noExport.SetOverrides(Dto("n", "noExport", At(12, 0), At(16, 0)));
        (await noExport.PassAtAsync(Noon)).ShouldBe(BatteryState.Stopped);

        Harness discharge = new(Noon);
        discharge.CarAmps = 16;
        discharge.SetOverrides(Dto("d", "discharge", At(12, 0), At(16, 0), 20));
        (await discharge.PassAtAsync(Noon)).ShouldBe(BatteryState.Stopped);
    }

    // ----- The inverter guard still applies -----

    [TestMethod]
    public async Task AnInverterThatRevertsAnOverridesCommand_IsStillHeldBack_ByTheWriteGuard()
    {
        Harness h = new(Noon);
        h.InverterObeys = false;
        h.SetOverrides(Dto("c", "charge", At(12, 0), At(16, 0), 90));

        await h.PassAtAsync(Noon);
        h.Sent.ShouldBe([BatteryState.ForceCharging]);

        // Inside the 30 s the inverter is given to obey, nothing is sent again
        await h.PassAtAsync(Noon.AddSeconds(10));
        h.Sent.Count.ShouldBe(1);

        // Judged at 30 s: it reverted, so the same command is held back rather than repeated
        await h.PassAtAsync(Noon.AddSeconds(31));
        h.Sent.Count.ShouldBe(1);
        await h.PassAtAsync(Noon.AddSeconds(60));
        h.Sent.Count.ShouldBe(1);
    }

    // ===================================================================================================================
    // The level battery action (owner, 2026-12-15): one target and four flags
    // ===================================================================================================================

    private static UsageBoostDto LevelDto(string id, DateTimeOffset start, DateTimeOffset end, double? target, bool chargeUp = false,
        bool dischargeDown = false, bool hold = false, bool noExport = false, DateTimeOffset? created = null) => new()
    {
        Id = id,
        Kind = "level",
        Start = start.ToString("O"),
        End = end.ToString("O"),
        TargetPercent = target,
        ChargeUp = chargeUp ? true : null,
        DischargeDown = dischargeDown ? true : null,
        Hold = hold ? true : null,
        NoExport = noExport ? true : null,
        Created = (created ?? start).ToString("O"),
    };

    private static BatteryOverrideEffect LevelEffect(bool chargeUp, bool dischargeDown, bool hold, bool noExport, double? target = 50) =>
        BatteryOverrides.At(BatteryOverrides.Current([LevelDto("l", At(11, 0), At(18, 0), target, chargeUp, dischargeDown, hold, noExport)], Noon), Noon);

    private static OverrideApplication ApplyLevel(bool chargeUp, bool dischargeDown, bool hold, bool noExport, double? soc,
        BatteryState underlying = BatteryState.NormalTOU, BatteryState current = BatteryState.NormalTOU, bool car = false, bool vppEvent = false,
        string? reached = null)
    {
        string? reachedId = reached;
        return BatteryOverrideRules.Apply(LevelEffect(chargeUp, dischargeDown, hold, noExport), underlying, current, soc, car, 20, ref reachedId, vppEvent);
    }

    // charge-up, discharge-down, hold, no-export, charge, the state the zones wanted, what the battery is told
    [TestMethod]
    [DataRow(true, false, false, false, 40.0, BatteryState.NormalTOU, BatteryState.ForceCharging)]
    [DataRow(true, false, false, false, 60.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(true, false, false, false, 60.0, BatteryState.ForceDischarging, BatteryState.ForceDischarging)]
    [DataRow(true, false, true, false, 40.0, BatteryState.NormalTOU, BatteryState.ForceCharging)]
    [DataRow(true, false, true, false, 50.0, BatteryState.NormalTOU, BatteryState.Stopped)]
    [DataRow(true, false, true, false, 60.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(true, false, true, false, 60.0, BatteryState.ForceDischarging, BatteryState.ForceDischarging)]
    [DataRow(false, true, false, false, 60.0, BatteryState.NormalTOU, BatteryState.ForceDischarging)]
    [DataRow(false, true, false, false, 40.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(false, true, false, true, 60.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(false, true, false, true, 60.0, BatteryState.ForceDischarging, BatteryState.NormalTOU)]
    [DataRow(false, true, false, true, 40.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(false, true, true, false, 60.0, BatteryState.NormalTOU, BatteryState.ForceDischarging)]
    [DataRow(false, true, true, false, 50.0, BatteryState.NormalTOU, BatteryState.Stopped)]
    [DataRow(false, true, true, false, 40.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(false, true, true, true, 60.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(false, true, true, true, 50.0, BatteryState.NormalTOU, BatteryState.Stopped)]
    [DataRow(true, true, false, false, 40.0, BatteryState.NormalTOU, BatteryState.ForceCharging)]
    [DataRow(true, true, false, false, 60.0, BatteryState.NormalTOU, BatteryState.ForceDischarging)]
    [DataRow(true, true, false, false, 50.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(true, true, false, true, 60.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    [DataRow(true, true, true, false, 40.0, BatteryState.NormalTOU, BatteryState.ForceCharging)]
    [DataRow(true, true, true, false, 60.0, BatteryState.NormalTOU, BatteryState.ForceDischarging)]
    [DataRow(true, true, true, false, 50.0, BatteryState.NormalTOU, BatteryState.Stopped)]
    [DataRow(false, false, true, false, 10.0, BatteryState.ForceCharging, BatteryState.Stopped)]
    [DataRow(false, false, true, false, 90.0, BatteryState.NormalTOU, BatteryState.Stopped)]
    [DataRow(false, false, true, true, 90.0, BatteryState.ForceDischarging, BatteryState.Stopped)]
    [DataRow(false, false, false, true, 90.0, BatteryState.ForceDischarging, BatteryState.NormalTOU)]
    [DataRow(false, false, false, true, 90.0, BatteryState.FeedInPriority, BatteryState.NormalTOU)]
    [DataRow(false, false, false, true, 90.0, BatteryState.ForceCharging, BatteryState.ForceCharging)]
    [DataRow(false, false, false, true, 90.0, BatteryState.NormalTOU, BatteryState.NormalTOU)]
    public void ALevel_DoesWhatItsFlagsSay(bool chargeUp, bool dischargeDown, bool hold, bool noExport, double soc, BatteryState underlying, BatteryState expected)
    {
        double? target = chargeUp || dischargeDown ? 50 : null;
        string? reachedId = null;
        BatteryOverrideEffect effect = LevelEffect(chargeUp, dischargeDown, hold, noExport, target);

        OverrideApplication applied = BatteryOverrideRules.Apply(effect, underlying, BatteryState.NormalTOU, soc, false, 20, ref reachedId);

        applied.State.ShouldBe(expected);
    }

    [TestMethod]
    public void ALevelWithOnlyHold_HoldsWithNoReading_AndOneThatMovesNeverStartsBlind()
    {
        ApplyLevel(false, false, true, false, null).State.ShouldBe(BatteryState.Stopped);
        ApplyLevel(true, false, false, false, null).State.ShouldBe(BatteryState.NormalTOU);
        ApplyLevel(false, true, false, false, null).State.ShouldBe(BatteryState.NormalTOU);
        // ...but a charge already running is kept
        ApplyLevel(true, false, false, false, null, current: BatteryState.ForceCharging).State.ShouldBe(BatteryState.ForceCharging);
    }

    [TestMethod]
    public void ALevelsCharge_StopsAtItsTarget_AndIsNotStartedAgainWithinTheHysteresis()
    {
        string? reachedId = null;
        BatteryOverrideEffect effect = LevelEffect(true, false, false, false);

        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.NormalTOU, 40, false, 20, ref reachedId).State.ShouldBe(BatteryState.ForceCharging);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.ForceCharging, 49, false, 20, ref reachedId).State.ShouldBe(BatteryState.ForceCharging);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.ForceCharging, 50, false, 20, ref reachedId).State.ShouldBe(BatteryState.NormalTOU);
        reachedId.ShouldBe("l");
        // Reached, it slips by a point: not started again until 2% below
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.NormalTOU, 49, false, 20, ref reachedId).State.ShouldBe(BatteryState.NormalTOU);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.NormalTOU, 48, false, 20, ref reachedId).State.ShouldBe(BatteryState.ForceCharging);
    }

    [TestMethod]
    public void ALevelsDischarge_StopsAtItsTarget_AndIsNotStartedAgainWithinTheHysteresis()
    {
        string? reachedId = null;
        BatteryOverrideEffect effect = LevelEffect(false, true, false, false);

        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.NormalTOU, 60, false, 20, ref reachedId).State.ShouldBe(BatteryState.ForceDischarging);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.ForceDischarging, 51, false, 20, ref reachedId).State.ShouldBe(BatteryState.ForceDischarging);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.ForceDischarging, 50, false, 20, ref reachedId).State.ShouldBe(BatteryState.NormalTOU);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.NormalTOU, 51, false, 20, ref reachedId).State.ShouldBe(BatteryState.NormalTOU);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.NormalTOU, 52, false, 20, ref reachedId).State.ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public void ALevelWithBothDirections_ReachedFromBelow_DoesNotThenDischargeForAPointAbove()
    {
        string? reachedId = null;
        BatteryOverrideEffect effect = LevelEffect(true, true, false, false);

        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.ForceCharging, 50, false, 20, ref reachedId).State.ShouldBe(BatteryState.NormalTOU);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.NormalTOU, 51, false, 20, ref reachedId).State.ShouldBe(BatteryState.NormalTOU);
        BatteryOverrideRules.Apply(effect, BatteryState.NormalTOU, BatteryState.NormalTOU, 52, false, 20, ref reachedId).State.ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public void ALevelWithNoExportAndDischargeDown_NeverForceDischarges_ItUsesTheBatteryForTheHouse()
    {
        OverrideApplication applied = ApplyLevel(false, true, false, true, 80);

        applied.State.ShouldBe(BatteryState.NormalTOU);
        applied.Changed.ShouldBeTrue();
        applied.Activity.ShouldBe(BatteryOverrides.LevelActivity.UsingDown);
        // with the car charging the battery does not feed it
        ApplyLevel(false, true, false, true, 80, car: true).State.ShouldBe(BatteryState.Stopped);
    }

    [TestMethod]
    public void TheCarChargingStop_YieldsToALevelsChargeUp_AndToNothingElseItDoes()
    {
        // charging up wins over the car's stop, as the charge kind does
        ApplyLevel(true, false, false, false, 30, underlying: BatteryState.Stopped, car: true).State.ShouldBe(BatteryState.ForceCharging);
        ApplyLevel(true, false, true, false, 30, underlying: BatteryState.Stopped, car: true).State.ShouldBe(BatteryState.ForceCharging);
        // at its level the car's stop stands (the zones' state, here Stopped), and a hold is a stop
        ApplyLevel(true, false, false, false, 60, underlying: BatteryState.Stopped, car: true).State.ShouldBe(BatteryState.Stopped);
        ApplyLevel(true, false, true, false, 50, underlying: BatteryState.Stopped, car: true).State.ShouldBe(BatteryState.Stopped);
        // a discharge never feeds the car
        ApplyLevel(false, true, false, false, 80, underlying: BatteryState.Stopped, car: true).State.ShouldBe(BatteryState.Stopped);
        // no-export leaves the car's stop as it is
        ApplyLevel(false, false, false, true, 80, underlying: BatteryState.Stopped, car: true).State.ShouldBe(BatteryState.Stopped);
    }

    [TestMethod]
    public void AVppExportEvent_StillExportsOverALevel_OnlyIfItDischargesDownWithExportAllowed()
    {
        // what the VPP plan decided is a force discharge
        ApplyLevel(false, true, false, false, 40, underlying: BatteryState.ForceDischarging, vppEvent: true).State.ShouldBe(BatteryState.ForceDischarging);
        ApplyLevel(false, true, false, false, 80, underlying: BatteryState.ForceDischarging, vppEvent: true).State.ShouldBe(BatteryState.ForceDischarging);
        ApplyLevel(false, true, false, true, 40, underlying: BatteryState.ForceDischarging, vppEvent: true).State.ShouldBe(BatteryState.NormalTOU);
        ApplyLevel(true, false, false, false, 60, underlying: BatteryState.ForceDischarging, vppEvent: true).State.ShouldBe(BatteryState.NormalTOU);
        ApplyLevel(true, false, true, false, 50, underlying: BatteryState.ForceDischarging, vppEvent: true).State.ShouldBe(BatteryState.Stopped);
        ApplyLevel(false, false, true, false, 90, underlying: BatteryState.ForceDischarging, vppEvent: true).State.ShouldBe(BatteryState.Stopped);
        ApplyLevel(false, false, false, true, 90, underlying: BatteryState.ForceDischarging, vppEvent: true).State.ShouldBe(BatteryState.NormalTOU);
        // outside an event a charge-up leaves another export alone
        ApplyLevel(true, false, false, false, 60, underlying: BatteryState.ForceDischarging, vppEvent: false).State.ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public void TheOlderKinds_BehaveExactlyAsBefore_WhateverAnEventDoes()
    {
        foreach ((string kind, BatteryState expected) in new[] { ("hold", BatteryState.Stopped), ("charge", BatteryState.ForceCharging), ("noExport", BatteryState.NormalTOU), ("discharge", BatteryState.ForceDischarging) })
        {
            string? reachedId = null;
            BatteryOverrideEffect effect = BatteryOverrides.At(BatteryOverrides.Current([Dto("o", kind, At(11, 0), At(16, 0), 50)], Noon), Noon);
            BatteryOverrideRules.Apply(effect, BatteryState.ForceDischarging, BatteryState.NormalTOU, 70.0 - (kind == "charge" ? 30 : 0), false, 20, ref reachedId)
                .State.ShouldBe(expected, kind);
        }
    }

    // ----- Reading, conflicts and boundaries -----

    [TestMethod]
    public void ALevel_IsReadWithItsFlags_AMissingFlagIsFalse_AndOneThatCannotActIsSkipped()
    {
        List<UsageBoostDto> dtos =
        [
            LevelDto("up", At(13, 0), At(14, 0), 80, chargeUp: true),
            LevelDto("down", At(13, 0), At(14, 0), 30, dischargeDown: true, noExport: true),
            LevelDto("hold only", At(13, 0), At(14, 0), null, hold: true),
            LevelDto("hold with a level", At(13, 0), At(14, 0), 70, hold: true),
            LevelDto("no export only", At(13, 0), At(14, 0), null, noExport: true),
            LevelDto("no flags", At(13, 0), At(14, 0), 80),
            LevelDto("up with no level", At(13, 0), At(14, 0), null, chargeUp: true),
            LevelDto("down with no level", At(13, 0), At(14, 0), null, dischargeDown: true, hold: true),
            LevelDto("level out of range", At(13, 0), At(14, 0), 140, chargeUp: true),
            LevelDto("ended", At(9, 0), At(10, 0), 80, chargeUp: true),
        ];

        List<BatteryOverride> current = BatteryOverrides.Current(dtos, Noon);

        current.Select(o => o.Id).OrderBy(i => i, StringComparer.Ordinal).ShouldBe(["down", "hold only", "hold with a level", "no export only", "up"]);
        BatteryOverride Get(string id) => current.Single(o => o.Id == id);
        BatteryOverride up = Get("up");
        (up.Kind, up.TargetPercent, up.ChargeUp, up.DischargeDown, up.Hold, up.NoExport).ShouldBe((BatteryOverrideKind.Level, 80.0, true, false, false, false));
        BatteryOverride down = Get("down");
        (down.ChargeUp, down.DischargeDown, down.Hold, down.NoExport).ShouldBe((false, true, false, true));
        // a level is not used when only holding or only forbidding export, whatever the page sent
        Get("hold only").TargetPercent.ShouldBeNull();
        Get("hold with a level").TargetPercent.ShouldBeNull();
        Get("hold with a level").Moves.ShouldBeFalse();
    }

    [TestMethod]
    public void ALevelEntry_IsNeverTakenForAUsageBoost_AndAUsageBoostIsNeverALevel()
    {
        List<UsageBoostDto> dtos = [LevelDto("l", At(13, 0), At(14, 0), 80, chargeUp: true)];
        dtos[0].Kwh = 5;

        UsageBoosts.Current(dtos, Noon).ShouldBeEmpty();
        BatteryOverrides.Current([new UsageBoostDto { Id = "u", Kwh = 3, Start = At(13, 0).ToString("O"), End = At(14, 0).ToString("O") }], Noon).ShouldBeEmpty();
    }

    [TestMethod]
    public void AnyTwoOverlappingActions_Conflict_AndTheNewestByCreatedWins()
    {
        // an older level and a newer charge: the charge, alone
        List<BatteryOverride> levelThenCharge = BatteryOverrides.Current(
        [
            LevelDto("level", At(12, 0), At(16, 0), 70, chargeUp: true, hold: true, created: At(11, 0)),
            Dto("charge", "charge", At(12, 0), At(14, 0), 90, created: At(11, 30)),
        ], Noon);
        BatteryOverrideEffect first = BatteryOverrides.At(levelThenCharge, At(13, 0));
        first.Mode!.Id.ShouldBe("charge");
        first.Level.ShouldBeNull();
        // after the charge ends the level is back in force
        BatteryOverrides.At(levelThenCharge, At(15, 0)).Level!.Id.ShouldBe("level");

        // a newer level over an older hold and an older no-export: the level, alone
        List<BatteryOverride> chargeThenLevel = BatteryOverrides.Current(
        [
            Dto("hold", "hold", At(12, 0), At(16, 0), created: At(11, 0)),
            Dto("no export", "noExport", At(12, 0), At(16, 0), created: At(11, 1)),
            LevelDto("level", At(12, 0), At(16, 0), 70, dischargeDown: true, created: At(11, 30)),
        ], Noon);
        BatteryOverrideEffect second = BatteryOverrides.At(chargeThenLevel, At(13, 0));
        second.Level!.Id.ShouldBe("level");
        second.Mode.ShouldBeNull();
        second.NoExport.ShouldBeNull();

        // two levels: the newer
        List<BatteryOverride> two = BatteryOverrides.Current(
        [
            LevelDto("old", At(12, 0), At(16, 0), 70, chargeUp: true, created: At(11, 0)),
            LevelDto("new", At(12, 0), At(14, 0), 40, dischargeDown: true, created: At(11, 5)),
        ], Noon);
        BatteryOverrides.At(two, At(13, 0)).Level!.Id.ShouldBe("new");
        BatteryOverrides.At(two, At(15, 0)).Level!.Id.ShouldBe("old");

        // a level that does not overlap a hold conflicts with nothing
        List<BatteryOverride> apart = BatteryOverrides.Current(
        [
            LevelDto("level", At(12, 0), At(13, 0), 70, chargeUp: true, created: At(11, 0)),
            Dto("hold", "hold", At(14, 0), At(15, 0), created: At(10, 0)),
        ], Noon);
        BatteryOverrides.At(apart, At(12, 30)).Level!.Id.ShouldBe("level");
        BatteryOverrides.At(apart, At(14, 30)).Mode!.Id.ShouldBe("hold");
    }

    [TestMethod]
    public void EditingALevel_ChangesItsKey_ItsFlagsAndLevelIncluded()
    {
        string KeyOf(UsageBoostDto dto) => BatteryOverrides.At(BatteryOverrides.Current([dto], Noon), Noon).Key;

        string baseline = KeyOf(LevelDto("l", At(11, 0), At(16, 0), 80, chargeUp: true));
        KeyOf(LevelDto("l", At(11, 0), At(16, 0), 70, chargeUp: true)).ShouldNotBe(baseline);
        KeyOf(LevelDto("l", At(11, 0), At(16, 0), 80, chargeUp: true, hold: true)).ShouldNotBe(baseline);
        KeyOf(LevelDto("l", At(11, 0), At(17, 0), 80, chargeUp: true)).ShouldNotBe(baseline);
        BatteryOverrideEffect.None.Key.ShouldNotBe(baseline);
    }

    [TestMethod]
    public void TheReasons_NameTheLevel_AndSayYourBatteryAction()
    {
        TimeZoneInfo zone = TimeZoneInfo.Utc;
        BatteryOverride up = BatteryOverrides.Current([LevelDto("l", At(11, 0), At(19, 0), 80, chargeUp: true)], Noon).Single();
        BatteryOverrides.LevelReason(up, BatteryOverrides.LevelActivity.Charging, "19:00").ShouldBe("Charging to 80%: your battery action until 19:00");
        BatteryOverrides.LevelReason(up, BatteryOverrides.LevelActivity.Holding, "19:00").ShouldBe("Holding at 80%: your battery action until 19:00");
        BatteryOverrides.LevelReason(up, BatteryOverrides.LevelActivity.Discharging, "19:00").ShouldBe("Discharging to 80%: your battery action until 19:00");
        BatteryOverrides.LevelReason(up, BatteryOverrides.LevelActivity.UsingDown, "19:00").ShouldBe("Using the battery down to 80% with no export: your battery action until 19:00");
        BatteryOverrides.Reason(BatteryOverrides.Current([LevelDto("h", At(11, 0), At(19, 0), null, hold: true)], Noon).Single(), zone, Noon, live: true)
            .ShouldBe("Holding: your battery action until 19:00");
        BatteryOverrides.Reason(BatteryOverrides.Current([LevelDto("n", At(11, 0), At(19, 0), null, noExport: true)], Noon).Single(), zone, Noon, live: true)
            .ShouldBe("No battery export: your battery action until 19:00");
    }

    // ----- The plan follows -----

    [TestMethod]
    public void ALevelThatMoves_FixesTheSlotsItCovers_ByInstant_AndLeavesTheRestFree()
    {
        List<AutoSlot> slots = Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("l", At(12, 37), At(14, 7), 70, chargeUp: true));

        foreach (AutoSlot slot in slots)
        {
            bool inside = slot.Start >= At(12, 37) && slot.Start < At(14, 7);
            (slot.Rule is SlotRule.OwnerOverride { Inner: SlotRule.Level }).ShouldBe(inside, $"slot {slot.Start:HH:mm}");
        }

        slots.Any(s => s.Start == At(12, 37)).ShouldBeTrue();
        slots.Any(s => s.Start == At(14, 7)).ShouldBeTrue();
    }

    [TestMethod]
    public void TheLevelsCharge_ThePlanChargesBelowIt_AndHoldsOrSelfUsesAtIt()
    {
        // 50% of 20.4 kWh is 10.2: well below 70%
        AutoPlan below = AutoPlanner.Plan(Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(18, 0), 70, chargeUp: true)), Battery, 10.2);
        below.Slots[0].Action.ShouldBe(AutoAction.Charge);
        below.Slots[0].Reason.ShouldBe("Charging to 70%: your battery action until 18:00");

        // At the level, charge-up alone leaves the plan free; with hold it holds there
        double atLevel = 20.4 * 0.7;
        AutoPlan free = AutoPlanner.Plan(Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(18, 0), 70, chargeUp: true)), Battery, atLevel);
        free.Slots[0].Action.ShouldNotBe(AutoAction.Charge);
        AutoPlan held = AutoPlanner.Plan(Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(18, 0), 70, chargeUp: true, hold: true)), Battery, atLevel);
        held.Slots[0].Action.ShouldBe(AutoAction.Hold);
        held.Slots[0].Reason.ShouldBe("Holding at 70%: your battery action until 18:00");
    }

    [TestMethod]
    public void TheLevelsDischarge_ThePlanExportsAboveIt_OrUsesTheBatteryWithNoExport_AndHoldsAtIt()
    {
        AutoPlan export = AutoPlanner.Plan(Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(18, 0), 30, dischargeDown: true)), Battery, 15);
        export.Slots[0].Action.ShouldBe(AutoAction.Export);
        export.Slots[0].Reason.ShouldBe("Discharging to 30%: your battery action until 18:00");

        AutoPlan noExport = AutoPlanner.Plan(Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(18, 0), 30, dischargeDown: true, noExport: true)), Battery, 15);
        noExport.Slots[0].Action.ShouldBe(AutoAction.SelfUse);
        noExport.Slots[0].Reason.ShouldBe("Using the battery down to 30% with no export: your battery action until 18:00");
        noExport.Slots.Where(p => p.Start < At(18, 0)).ShouldAllBe(p => p.Action != AutoAction.Export && p.Action != AutoAction.FeedIn);

        // Below the level a discharge-down does nothing, with hold it holds at the level
        AutoPlan atLevel = AutoPlanner.Plan(Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(18, 0), 30, dischargeDown: true, hold: true)), Battery, 20.4 * 0.3);
        atLevel.Slots[0].Action.ShouldBe(AutoAction.Hold);
    }

    [TestMethod]
    public void ALevelThatOnlyHoldsOrOnlyForbidsExport_IsThePlanOfTheOldHoldAndNoExport()
    {
        List<AutoSlot> hold = Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("h", At(12, 0), At(14, 0), null, hold: true));
        hold[0].Rule.ShouldBeOfType<SlotRule.OwnerOverride>().Inner.ShouldBeOfType<SlotRule.HoldOnly>();
        AutoPlan holding = AutoPlanner.Plan(hold, Battery, 10.2);
        holding.Slots[0].Action.ShouldBe(AutoAction.Hold);
        holding.Slots[0].Reason.ShouldBe("Holding: your battery action until 14:00");

        List<AutoSlot> noExport = Slots(Request(Noon, _ => new SlotRule.ExportTo(20.4 * 0.2)), AutoPlanService.PlanDays, LevelDto("n", At(12, 0), At(23, 59), null, noExport: true));
        AutoPlanner.Plan(noExport, Battery, 15).Slots.Where(p => p.Start < At(23, 59)).ShouldAllBe(p => p.Action != AutoAction.Export && p.Action != AutoAction.FeedIn);
    }

    [TestMethod]
    public void ALevel_OverAnExportEvent_WinsUnlessItDischargesDownWithExportAllowed()
    {
        VppEvent evt = new(At(13, 0), At(14, 0), VppEventDirection.Export, false);
        AutoPlanRequest request = Request(Noon, events: [evt]);

        foreach ((string name, UsageBoostDto dto, bool keeps) in new (string, UsageBoostDto, bool)[]
        {
            ("charge up", LevelDto("l", At(12, 30), At(14, 30), 90, chargeUp: true), false),
            ("charge up and hold", LevelDto("l", At(12, 30), At(14, 30), 90, chargeUp: true, hold: true), false),
            ("hold", LevelDto("l", At(12, 30), At(14, 30), null, hold: true), false),
            ("no export", LevelDto("l", At(12, 30), At(14, 30), null, noExport: true), false),
            ("discharge down and no export", LevelDto("l", At(12, 30), At(14, 30), 30, dischargeDown: true, noExport: true), false),
            ("discharge down", LevelDto("l", At(12, 30), At(14, 30), 30, dischargeDown: true), true),
        })
        {
            List<AutoSlot> slots = Slots(request, AutoPlanService.ProjectionDays, dto);
            slots.Where(s => s.Start >= At(13, 0) && s.Start < At(14, 0)).ShouldAllBe(s => s.IsVppExport == keeps, name);
        }

        List<AutoSlot> discharge = Slots(request, AutoPlanService.ProjectionDays, LevelDto("l", At(12, 30), At(14, 30), 30, dischargeDown: true));
        AutoPlanner.Plan(discharge, Battery, 15).Slots.Where(p => p.Start >= At(13, 0) && p.Start < At(14, 0)).ShouldAllBe(p => p.Action == AutoAction.Export);
    }

    [TestMethod]
    public void ACarCharging_StillLetsALevelsChargeUpCharge_ButStopsItsDischarge()
    {
        AutoPlanRequest request = Request(Noon, car: true);

        AutoPlanner.Plan(Slots(request, AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(14, 0), 90, chargeUp: true)), Battery, 10.2).Slots[0].Action.ShouldBe(AutoAction.Charge);
        AutoPlanner.Plan(Slots(request, AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(14, 0), 30, dischargeDown: true)), Battery, 10.2).Slots[0].Action.ShouldBe(AutoAction.Hold);
    }

    [TestMethod]
    public void AWhatIfWithNoExport_TakesTheDischargeOutOfALevel()
    {
        List<AutoSlot> slots = Slots(Request(Noon), AutoPlanService.PlanDays, LevelDto("l", At(12, 0), At(14, 0), 30, dischargeDown: true, hold: true));
        SlotRule.Level level = slots[0].Rule.ShouldBeOfType<SlotRule.OwnerOverride>().Inner.ShouldBeOfType<SlotRule.Level>();
        level.DischargeDown.ShouldBeTrue();

        ProjectionScenario scenario = new(1, 1, ExportAllowed: false);
        List<AutoSlot> noExport = scenario.Apply(slots);

        // The level keeps its shape (its hold still applies); the override's own no-export turns its discharge into self-use.
        SlotRule.OwnerOverride changed = noExport[0].Rule.ShouldBeOfType<SlotRule.OwnerOverride>();
        changed.NoExport.ShouldBeTrue();
        changed.Inner.ShouldBeOfType<SlotRule.Level>().Hold.ShouldBeTrue();
        AutoPlanner.Plan(noExport, scenario.Apply(Battery), 15).Slots.Where(p => p.Start < At(14, 0)).ShouldAllBe(p => p.Action != AutoAction.Export);
    }

    [TestMethod]
    public void AnEntry200DaysAhead_IsKept_ButCountsNothingUntilItsSlotsAreInsideTheHorizon()
    {
        DateTimeOffset start = At(16, 0).AddDays(200);
        UsageBoostDto far = LevelDto("far", start, start.AddHours(2), 80, chargeUp: true);

        // Read, so it is kept in the list and not lost
        BatteryOverrides.Current([far], Noon).ShouldHaveSingleItem();
        // Not in force now, so the controller sees nothing
        BatteryOverrides.At(BatteryOverrides.Current([far], Noon), Noon).IsNone.ShouldBeTrue();
        // The plan and the 7-day projection plan nothing for it
        Slots(Request(Noon), AutoPlanService.PlanDays, far).Count(s => s.Rule is SlotRule.OwnerOverride).ShouldBe(0);
        Slots(Request(Noon), AutoPlanService.ProjectionDays, far).Count(s => s.Rule is SlotRule.OwnerOverride).ShouldBe(0);

        // 195 days later its day is inside the horizon, and it counts
        Slots(Request(Noon.AddDays(195)), AutoPlanService.ProjectionDays, far).Count(s => s.Rule is SlotRule.OwnerOverride).ShouldBeGreaterThan(0);
    }

    [TestMethod]
    public void AnEntry366DaysAheadAndAPastOne_AreReadAsExpected_AndOnlyTheComingOneIsReturned()
    {
        UsageBoostDto year = LevelDto("year", At(16, 0).AddDays(366), At(17, 0).AddDays(366), 80, chargeUp: true);
        UsageBoostDto past = LevelDto("past", At(8, 0).AddDays(-100), At(9, 0).AddDays(-100), 80, chargeUp: true);

        BatteryOverrides.Current([year, past], Noon).Select(o => o.Id).ShouldBe(["year"]);
    }

    // ----- Retention: a year of history -----

    private static HomeAssistant.Functions.Models.DeviceSettingsDto StoredWith(params (string Id, string Kind, DateTimeOffset End)[] entries) => new()
    {
        Battery = new HomeAssistant.Functions.Models.BatterySettingsDto
        {
            UsageBoosts =
            [
                .. entries.Select(e => new HomeAssistant.Functions.Models.UsageBoostDto
                {
                    Id = e.Id,
                    Kind = e.Kind,
                    Kwh = e.Kind == "usage" ? 2 : 0,
                    Start = e.End.AddHours(-1).ToString("O"),
                    End = e.End.ToString("O"),
                }),
            ],
        },
    };

    [TestMethod]
    public void TheFunctionsApp_KeepsAnEntryUntil365DaysAfterItEnded_ForEveryKind_AndThenDropsIt()
    {
        string[] kinds = ["usage", "charge", "hold", "discharge", "noExport", "level"];
        HomeAssistant.Functions.Models.DeviceSettingsDto settings = StoredWith([
            .. kinds.Select(k => ($"{k} 364", k, Noon.AddDays(-364))),
            .. kinds.Select(k => ($"{k} 366", k, Noon.AddDays(-366))),
        ]);

        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeTrue();

        settings.Battery!.UsageBoosts!.Select(b => b.Id).ShouldBe(kinds.Select(k => $"{k} 364"));
        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeFalse();
    }

    [TestMethod]
    public void TheFunctionsApp_KeepsAnEntryThatEndedAMomentAgo_OneRunning_AndOneAYearAhead()
    {
        HomeAssistant.Functions.Models.DeviceSettingsDto settings = StoredWith(
            ("moments ago", "level", Noon.AddMinutes(-1)),
            ("running", "level", Noon.AddHours(1)),
            ("a year ahead", "level", Noon.AddDays(366)),
            ("exactly a year", "level", Noon.AddDays(-365)));

        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeTrue();

        settings.Battery!.UsageBoosts!.Select(b => b.Id).ShouldBe(["moments ago", "running", "a year ahead"]);
    }

    [TestMethod]
    public void ALevelEntry_SurvivesTheFunctionsAppsJson_WithEveryField()
    {
        string body = """
            { "battery": { "usageBoosts": [
              { "id": "l", "kind": "level", "start": "2026-12-15T16:00:00Z", "end": "2026-12-15T19:00:00Z", "created": "2026-12-15T10:00:00Z",
                "targetPercent": 80, "chargeUp": true, "dischargeDown": false, "hold": true, "noExport": true, "name": "Peak" }
            ] } }
            """;
        HomeAssistant.Functions.Models.DeviceSettingsDto settings =
            System.Text.Json.JsonSerializer.Deserialize<HomeAssistant.Functions.Models.DeviceSettingsDto>(body, HomeAssistant.Functions.JsonConfiguration.CreateOptions())!;

        UsageBoostRetention.DropExpired(settings, Noon).ShouldBeFalse();
        string stored = System.Text.Json.JsonSerializer.Serialize(settings, HomeAssistant.Functions.JsonConfiguration.CreateOptions());
        // The app reads what Functions stored, through its own DTO
        DeviceSettingsDto read = System.Text.Json.JsonSerializer.Deserialize<DeviceSettingsDto>(stored, HomeAssistant.Functions.JsonConfiguration.CreateOptions())!;

        BatteryOverride level = BatteryOverrides.Current(read.Battery!.UsageBoosts, Noon).Single();
        (level.Kind, level.TargetPercent, level.ChargeUp, level.DischargeDown, level.Hold, level.NoExport)
            .ShouldBe((BatteryOverrideKind.Level, 80.0, true, false, true, true));
        read.Battery.UsageBoosts![0].Name.ShouldBe("Peak");
    }

    // ----- The controller, with fakes -----

    [TestMethod]
    public async Task ALevelChargeUp_ChargesToItsLevel_ThenLeavesTheBatteryToTheRest_AndTheDecisionNamesTheLevel()
    {
        Harness h = new(Noon);
        h.Soc = 60;
        h.SetOverrides(LevelDto("l", At(12, 0), At(19, 0), 80, chargeUp: true));
        h.Sut.Start();

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceCharging);
        h.Soc = 80;
        (await h.PassAtAsync(Noon.AddMinutes(30))).ShouldBe(BatteryState.NormalTOU);

        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(2);
        decisions[0].Cause.ShouldBe("boost");
        decisions[0].Reason.ShouldBe("Charging to 80%: your battery action until 19:00");
    }

    [TestMethod]
    public async Task ALevelWithChargeUpAndHold_ChargesThenHoldsAtTheLevel_WithAHoldingReason()
    {
        Harness h = new(Noon);
        h.Soc = 60;
        h.SetOverrides(LevelDto("l", At(12, 0), At(19, 0), 80, chargeUp: true, hold: true));
        h.Sut.Start();

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceCharging);
        h.Soc = 80;
        (await h.PassAtAsync(Noon.AddMinutes(30))).ShouldBe(BatteryState.Stopped);

        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(2);
        decisions[1].Reason.ShouldBe("Holding at 80%: your battery action until 19:00");
        // Above it, it runs normally until it falls to the level
        h.Soc = 90;
        (await h.PassAtAsync(Noon.AddMinutes(60))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 80;
        (await h.PassAtAsync(Noon.AddMinutes(90))).ShouldBe(BatteryState.Stopped);
    }

    [TestMethod]
    public async Task ALevelThatOnlyHolds_HoldsLikeTheOldHold_WithItsOwnWords()
    {
        Harness h = new(At(11, 59));
        h.SetOverrides(LevelDto("l", At(12, 0), At(13, 0), null, hold: true));
        h.Sut.Start();

        (await h.PassAtAsync(At(11, 59))).ShouldBe(BatteryState.NormalTOU);
        (await h.PassAtAsync(At(12, 0))).ShouldBe(BatteryState.Stopped);
        (await h.PassAtAsync(At(13, 0))).ShouldBe(BatteryState.NormalTOU);

        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(2);
        decisions[0].Reason.ShouldBe("Holding: your battery action until 13:00");
    }

    [TestMethod]
    public async Task ALevelNoExport_OverAnExportZone_IsTheOldNoExport_WithItsOwnWords()
    {
        Harness h = new(At(11, 59));
        h.Zone(BatteryZoneAction.Export, 20);
        h.SetOverrides(LevelDto("l", At(12, 0), At(13, 0), null, noExport: true));
        h.Sut.Start();

        (await h.PassAtAsync(At(11, 59))).ShouldBe(BatteryState.ForceDischarging);
        (await h.PassAtAsync(At(12, 0))).ShouldBe(BatteryState.NormalTOU);
        (await h.PassAtAsync(At(13, 0))).ShouldBe(BatteryState.ForceDischarging);

        List<BatteryDecisionDto> decisions = await h.WaitForDecisionsAsync(3);
        decisions[1].Cause.ShouldBe("boost");
        decisions[1].Reason.ShouldBe("No battery export: your battery action until 13:00");
    }

    [TestMethod]
    public async Task ALevel_DuringAnExportEvent_WinsAndSaysWhatItReplaced_UnlessItDischargesDownWithExportAllowed()
    {
        Harness hold = new(Noon);
        AnExportEventNow(hold);
        hold.SetOverrides(LevelDto("l", At(11, 0), At(16, 0), 80, chargeUp: true, hold: true));
        (await hold.PassAtAsync(Noon)).ShouldBe(BatteryState.Stopped);
        BatteryDecisionDto decision = (await hold.WaitForDecisionsAsync(1)).Single();
        decision.Cause.ShouldBe("boost");
        decision.Reason.ShouldEndWith("(instead of the VPP export event at 12:00)");

        // Charging up alone, with the battery above the level: the event does not export either
        Harness up = new(Noon);
        AnExportEventNow(up);
        up.SetOverrides(LevelDto("l", At(11, 0), At(16, 0), 60, chargeUp: true));
        (await up.PassAtAsync(Noon)).ShouldBe(BatteryState.NormalTOU);

        Harness down = new(Noon);
        AnExportEventNow(down);
        down.SetOverrides(LevelDto("l", At(11, 0), At(16, 0), 50, dischargeDown: true));
        (await down.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceDischarging);
        down.Soc = 50;
        (await down.PassAtAsync(Noon.AddMinutes(10))).ShouldBe(BatteryState.ForceDischarging);

        Harness noExport = new(Noon);
        AnExportEventNow(noExport);
        noExport.SetOverrides(LevelDto("l", At(11, 0), At(16, 0), 50, dischargeDown: true, noExport: true));
        (await noExport.PassAtAsync(Noon)).ShouldBe(BatteryState.NormalTOU);
    }

    [TestMethod]
    public async Task TheCarChargingStop_YieldsToALevelsChargeUp_InTheController()
    {
        Harness charging = new(Noon);
        charging.CarAmps = 16;
        charging.SetOverrides(LevelDto("l", At(12, 0), At(16, 0), 80, chargeUp: true));
        (await charging.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceCharging);
        charging.Soc = 80;
        (await charging.PassAtAsync(Noon.AddMinutes(10))).ShouldBe(BatteryState.Stopped);

        Harness discharge = new(Noon);
        discharge.CarAmps = 16;
        discharge.SetOverrides(LevelDto("l", At(12, 0), At(16, 0), 20, dischargeDown: true));
        (await discharge.PassAtAsync(Noon)).ShouldBe(BatteryState.Stopped);
    }

    [TestMethod]
    public async Task AnEntryFarAhead_IsWaitedForInStretches_NotWithOneTimerTheLengthOfTheWait()
    {
        Harness h = new(Noon);
        h.SetOverrides(LevelDto("far", Noon.AddDays(200), Noon.AddDays(200).AddHours(2), 80, chargeUp: true));

        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.NormalTOU);

        ScheduledDelays(h).ShouldContain(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(1));
        ScheduledDelays(h).ShouldAllBe(d => d < TimeSpan.FromDays(100));

        // The stretch ends: another is scheduled rather than the wait being forgotten
        h.Scheduler.ClearReceivedCalls();
        (await h.PassAtAsync(Noon.AddHours(12).AddSeconds(2))).ShouldBe(BatteryState.NormalTOU);
        ScheduledDelays(h).ShouldContain(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(1));
    }

    // ----- A level in an Auto zone: the plan echoes the level, and the controller's latch still applies -----

    private static Harness AnAutoHarnessWhosePlanFollowsTheCharge(Func<double, AutoAction> action)
    {
        Harness h = new(Noon);
        h.Zone(BatteryZoneAction.Auto, 20, "auto");
        // The plan is made from the real charge each pass, and under a level it says charge below the level and export above it
        h.Plans.GetPlanAsync(Arg.Any<AutoPlanRequest>(), Arg.Any<bool>())
            .Returns(_ => Task.FromResult<AutoPlan?>(new AutoPlan([new PlannedSlot(Noon, 0.5, action(h.Soc), 10, 10, 0, 0.5, 0, 1, 0, 0, "x")], 0)));
        h.Sut.Start();
        return h;
    }

    [TestMethod]
    public async Task InAnAutoZone_ALevelsChargeIsNotRestartedAtOnePercentBelow_ByThePlansEcho()
    {
        Harness h = AnAutoHarnessWhosePlanFollowsTheCharge(soc => soc < 80 ? AutoAction.Charge : AutoAction.SelfUse);
        h.SetOverrides(LevelDto("l", At(11, 0), At(19, 0), 80, chargeUp: true));

        h.Soc = 60;
        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceCharging);
        h.Soc = 80;
        (await h.PassAtAsync(Noon.AddMinutes(1))).ShouldBe(BatteryState.NormalTOU);
        // The plan, made from the real charge, says charge again at 79; the level's own latch says not until 78
        h.Soc = 79;
        (await h.PassAtAsync(Noon.AddMinutes(2))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 78;
        (await h.PassAtAsync(Noon.AddMinutes(3))).ShouldBe(BatteryState.ForceCharging);
    }

    [TestMethod]
    public async Task InAnAutoZone_ALevelsDischargeIsNotRestartedAtOnePercentAbove_ByThePlansEcho()
    {
        Harness h = AnAutoHarnessWhosePlanFollowsTheCharge(soc => soc > 40 ? AutoAction.Export : AutoAction.SelfUse);
        h.SetOverrides(LevelDto("l", At(11, 0), At(19, 0), 40, dischargeDown: true));

        h.Soc = 60;
        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceDischarging);
        h.Soc = 40;
        (await h.PassAtAsync(Noon.AddMinutes(1))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 41;
        (await h.PassAtAsync(Noon.AddMinutes(2))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 42;
        (await h.PassAtAsync(Noon.AddMinutes(3))).ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task InAnAutoZone_ALevelWithBothDirections_DoesNotFlipBetweenChargeAndDischargeAroundItsLevel()
    {
        Harness h = AnAutoHarnessWhosePlanFollowsTheCharge(soc => soc < 50 ? AutoAction.Charge : soc > 50 ? AutoAction.Export : AutoAction.SelfUse);
        h.SetOverrides(LevelDto("l", At(11, 0), At(19, 0), 50, chargeUp: true, dischargeDown: true));

        h.Soc = 40;
        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceCharging);
        h.Soc = 50;
        (await h.PassAtAsync(Noon.AddMinutes(1))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 51;
        (await h.PassAtAsync(Noon.AddMinutes(2))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 49;
        (await h.PassAtAsync(Noon.AddMinutes(3))).ShouldBe(BatteryState.NormalTOU);
        h.Soc = 52;
        (await h.PassAtAsync(Noon.AddMinutes(4))).ShouldBe(BatteryState.ForceDischarging);
    }

    [TestMethod]
    public async Task InAManualImportZone_ALevelsChargeUpLeavesTheZonesOwnChargeStanding_InsideItsBand()
    {
        Harness h = new(Noon);
        h.Zone(BatteryZoneAction.Import, 100);
        h.SetOverrides(LevelDto("l", At(11, 0), At(19, 0), 80, chargeUp: true));

        h.Soc = 79;
        (await h.PassAtAsync(Noon)).ShouldBe(BatteryState.ForceCharging);
        h.Soc = 80;
        (await h.PassAtAsync(Noon.AddMinutes(1))).ShouldBe(BatteryState.ForceCharging);
        h.Soc = 79;
        (await h.PassAtAsync(Noon.AddMinutes(2))).ShouldBe(BatteryState.ForceCharging);
    }
}
