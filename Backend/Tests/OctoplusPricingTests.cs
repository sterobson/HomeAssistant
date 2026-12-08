using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using NetDaemon.HassModel.Entities;

namespace HomeAssistant.Tests;

/// <summary>
/// How the plan prices a joined Power Down or Power Up (owner, 2026-12-08): points on the net import, both in the choice and in the
/// cost. All with fakes; nothing is read from or sent to Home Assistant.
/// </summary>
[TestClass]
public sealed class OctoplusPricingTests
{
    private static readonly DateTimeOffset Noon = PowerDownFixtures.Utc(12, 8, 12);
    private static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);
    private static readonly AutoBattery Battery = new(20.4, 3, 5, 8, 3.68, LoadMargin: 1);

    private static AutoPlan Plan(List<AutoSlot> slots, double soc, AutoBattery? battery = null) =>
        AutoPlanner.Plan(slots, battery ?? Battery, soc, displayZone: PowerDownFixtures.London);

    /// <summary>17:00 to 03:00: the day rate until 23:30, then the night rate, 12p export. The session is the first hour.</summary>
    private static List<AutoSlot> Evening(PowerDownWindow? window, double load = 0.5, bool vpp = false) =>
        Enumerable.Range(0, 20)
            .Select(i => new AutoSlot(Five.AddMinutes(30 * i), 0.5, i < 13 ? 35.6 : 7.6, 12, 0, load, vpp && i < 2, false, new SlotRule.Free(),
                PowerDown: i < 2 ? window : null))
            .ToList();

    private static PowerDownWindow Session(int points) => new(Five, Five.AddHours(1), PowerDownRules.PencePerKwh(points));

    [TestMethod]
    public void APowerDown_RaisesExport_AgainstTheSameDayWithoutIt()
    {
        // Export pays 5p and the night is 7.6p, so on an ordinary day nothing is worth exporting. The session's points make it worth it.
        List<AutoSlot> Day(PowerDownWindow? window) => [.. Evening(window, load: 0.2).Select(s => s with { ExportPence = 5 })];

        AutoPlan without = Plan(Day(null), 18);
        AutoPlan with = Plan(Day(Session(144)), 18);

        without.Slots.Take(2).Sum(s => s.ExportKwh).ShouldBe(0, 1e-6);
        with.Slots.Take(2).Sum(s => s.ExportKwh).ShouldBe(2 * 3.68 * 0.5, 1e-6);
        with.Slots.Take(2).ShouldAllBe(s => s.Action == AutoAction.Export && s.ImportKwh == 0);
    }

    [TestMethod]
    public void APowerDown_MovesImportOutOfTheSession()
    {
        // Self-use is forced outside the session, so only the session differs: the battery is nearly at its floor, and the plan
        // without a session spends it first, while with one it is kept for the session's half hours.
        List<AutoSlot> Day(PowerDownWindow? window) =>
        [
            .. Enumerable.Range(0, 6).Select(i => new AutoSlot(Five.AddMinutes(30 * (i - 4)), 0.5, 35.6, 12, 0, 0.5, false, false,
                new SlotRule.Free(), PowerDown: i >= 4 ? window : null))
        ];

        AutoPlan without = Plan(Day(null), 4.1);
        AutoPlan with = Plan(Day(Session(144)), 4.1);

        without.Slots.Skip(4).Sum(s => s.ImportKwh).ShouldBeGreaterThan(0.5);
        with.Slots.Skip(4).Sum(s => s.ImportKwh).ShouldBe(0, 0.06);
    }

    [TestMethod]
    public void APowerDown_PaysForNetExport_InTheRealCost_AndTakesNothingBack()
    {
        // 18p a kWh (144 points) on top of the 12p export, on the net of the two.
        AutoSlot export = new(Five, 0.5, 35.6, 12, 0, 0.2, false, false, new SlotRule.ExportTo(0));
        AutoBattery battery = Battery;

        PlannedSlot plain = Plan([export], 18, battery).Slots.Single();
        PlannedSlot session = Plan([export with { PowerDown = Session(144) }], 18, battery).Slots.Single();

        session.ExportKwh.ShouldBe(plain.ExportKwh, 1e-9);
        session.CostPence.ShouldBe(plain.CostPence - (plain.ExportKwh * 18), 1e-6);

        // Importing in a session costs what it costs: no points are taken back.
        AutoSlot import = new(Five, 0.5, 35.6, 12, 0, 1, false, false, new SlotRule.HoldOnly());
        Plan([import with { PowerDown = Session(144) }], 10).CostPence.ShouldBe(Plan([import], 10).CostPence, 1e-9);
    }

    [TestMethod]
    [DataRow(144)]
    [DataRow(234)]
    [DataRow(800)]
    public void APowerDown_NeverSellsEnergyTheEveningNeeds_HoweverManyPoints(int points)
    {
        // Above about 180 points, 12p and the points would beat the 35.6p the house pays to buy the energy back. The plan still keeps it.
        AutoPlan plan = Plan(Evening(Session(points)), 7);

        plan.Slots.Take(13).ShouldAllBe(s => s.Action != AutoAction.Export);
        plan.Slots.Take(2).Sum(s => s.ImportKwh).ShouldBe(0, 1e-6);
    }

    /// <summary>12:00 to 20:00 at one price, so nothing is worth buying; the Power Up is 13:00 to 14:00.</summary>
    private static List<AutoSlot> FlatDay(PowerUpWindow? window, bool vpp = false, double freeKwh = 0) =>
        Enumerable.Range(0, 16)
            .Select(i => new AutoSlot(Noon.AddMinutes(30 * i), 0.5, 35.6, 12, 0, 0.5, vpp && i is 2 or 3, false, new SlotRule.Free(),
                FreeImportKwh: i is 2 or 3 ? freeKwh : 0, PowerUp: i is 2 or 3 ? window : null))
            .ToList();

    private static readonly PowerUpWindow OneToTwo = new(Noon.AddHours(1), Noon.AddHours(2));

    [TestMethod]
    public void APowerUp_ChargesTheBatteryFromTheGrid_WhereItOtherwiseWouldNot()
    {
        AutoPlan without = Plan(FlatDay(null), 8);
        AutoPlan with = Plan(FlatDay(OneToTwo), 8);

        without.Slots.ShouldAllBe(s => s.Action != AutoAction.Charge);
        with.Slots[2].Action.ShouldBe(AutoAction.Charge);
        with.Slots[3].Action.ShouldBe(AutoAction.Charge);
        with.Slots[2].ImportKwh.ShouldBeGreaterThan(2);
        with.Slots[2].CostPence.ShouldBe(0, 1e-6);
        with.Slots[2].Reason.ShouldBe("Power Up 13:00-14:00: charging, as Octopus pays the import price back");
        with.CostPence.ShouldBeLessThan(without.CostPence);
    }

    [TestMethod]
    public void AFullBattery_WaitsThroughAPowerUp_RatherThanFeedingTheHouse()
    {
        // Full when the hour starts.
        AutoPlan plan = Plan([.. FlatDay(OneToTwo).Skip(2)], 20.4);

        plan.Slots.Take(2).ShouldAllBe(s => s.Action == AutoAction.Hold && Math.Abs(s.CostPence) < 1e-6);
        plan.Slots[0].Reason.ShouldBe("Power Up 13:00-14:00: the battery waits and the house uses grid power, which Octopus pays back");
    }

    [TestMethod]
    public void APowerUp_LeavesARuleSlotsActionAlone()
    {
        List<AutoSlot> slots = [.. FlatDay(OneToTwo).Select(s => s with { Rule = new SlotRule.SelfUseOnly() })];

        AutoPlan plan = Plan(slots, 8);

        plan.Slots.ShouldAllBe(s => s.Action == AutoAction.SelfUse);
        plan.Slots[2].Reason.ShouldNotStartWith("Power Up");
    }

    [TestMethod]
    [DataRow(6.0)]
    [DataRow(18.0)]
    public void AVppExportEvent_OverridesBoth(double soc)
    {
        List<AutoSlot> plain = Evening(null, vpp: true);
        List<AutoSlot> down = Evening(Session(144), vpp: true);
        List<AutoSlot> up = [.. plain.Select((s, i) => s with { PowerUp = i < 2 ? new PowerUpWindow(Five, Five.AddHours(1)) : null })];

        AutoPlan expected = Plan(plain, soc);

        foreach (List<AutoSlot> slots in new[] { down, up })
        {
            AutoPlan plan = Plan(slots, soc);
            plan.Slots.ShouldBe(expected.Slots);
            plan.CostPence.ShouldBe(expected.CostPence);
        }
    }

    [TestMethod]
    public void AHappyHour_StaysFreeImport_AndAPowerUpAddsNothingToIt()
    {
        AutoPlan hour = Plan(FlatDay(null, freeKwh: 8), 8);
        AutoPlan both = Plan(FlatDay(OneToTwo, freeKwh: 8), 8);

        both.Slots.ShouldBe(hour.Slots);
        both.Slots[2].Reason.ShouldStartWith("Happy Hour");
    }

    private static List<AutoSlot> Built(PowerDownPlan? powerDowns = null, IReadOnlyList<PowerUpWindow>? powerUps = null,
        IReadOnlyList<HappyHourWindow>? happyHours = null, params VppEvent[] events)
    {
        AutoPlanRequest request = new(Noon, 30, AutoAction.SelfUse, 15, [new PricePoint(PowerDownFixtures.Utc(12, 8, 0), 35.6, 12)],
            events, _ => new SlotRule.Free(), false, 20.4, 3680, 5, 8);
        Dictionary<DateOnly, double?[]> noPast = [];
        Dictionary<DateTime, double> noHours = [];
        return AutoPlanService.BuildSlotsWithCar(request, PowerDownFixtures.London, 2, noPast, noPast, noHours, noHours, [], null,
            powerDowns: powerDowns, happyHours: happyHours, powerUps: powerUps).Slots;
    }

    [TestMethod]
    public void AnUnjoinedPowerDown_ChangesNothing()
    {
        // With no trim: an offered session still counts towards the times the export is trimmed.
        PowerDownPlan offered = new([PowerDownFixtures.Session(Five)], 0);

        Built(offered).ShouldBe(Built(null));
        Built(offered).ShouldAllBe(s => s.PowerDown == null);
        Built(new PowerDownPlan([PowerDownFixtures.Session(Five, joined: true)], 0)).Count(s => s.PowerDown != null).ShouldBe(2);
    }

    [TestMethod]
    public void OnlyTheSlotsInAJoinedPowerUp_HaveIt_AndTheOthersComeFirst()
    {
        PowerUpWindow window = new(Five, Five.AddHours(1));

        Built(powerUps: [window]).Where(s => s.PowerUp != null).Select(s => s.Start).ShouldBe([Five, Five.AddMinutes(30)]);
        Built(powerUps: []).ShouldBe(Built());

        VppEvent vpp = new(Five, Five.AddMinutes(30), VppEventDirection.Export, false);
        Built(powerUps: [window], events: vpp).Single(s => s.PowerUp != null).Start.ShouldBe(Five.AddMinutes(30));
        Built(new PowerDownPlan([PowerDownFixtures.Session(Five, joined: true)], 0), [window]).ShouldAllBe(s => s.PowerUp == null);
        Built(powerUps: [window], happyHours: [new HappyHourWindow(Five, Five.AddHours(1))]).ShouldAllBe(s => s.PowerUp == null);
    }

    [TestMethod]
    public void JoinedPowerUps_AreTheAccountsOwnEvents_LessTheHappyHoursTheAppAskedFor()
    {
        // The public free electricity sessions carry a code, and an offered one is not joined: neither counts.
        PowerUpEntity entity = new(HappyHourFixtures.EventsEntity,
            [new PowerUpEvent("7", "TURN_UP_7", Five.AddDays(2), Five.AddDays(2).AddHours(1), "available")],
            [
                new PowerUpEvent("1", "13", Five, Five.AddHours(1), null),
                new PowerUpEvent("2", null, Five.AddDays(1), Five.AddDays(1).AddHours(1), null),
                new PowerUpEvent("3", null, Five.AddDays(4), Five.AddDays(4).AddHours(1), null),
                new PowerUpEvent("4", null, Five.AddDays(-30), Five.AddDays(-30).AddHours(1), null),
            ]);

        IReadOnlyList<PowerUpWindow> joined = HappyHours.JoinedPowerUps(entity,
            [new HappyHourWindow(Five.AddDays(4), Five.AddDays(4).AddHours(1))], Five.AddDays(-14));

        joined.ShouldBe([new PowerUpWindow(Five.AddDays(1), Five.AddDays(1).AddHours(1))]);
    }

    [TestMethod]
    public async Task ANewPowerUp_ReMakesThePlan_AndWakesTheControllerAtItsStart()
    {
        DateTimeOffset nine = PowerDownFixtures.Utc(12, 6, 9);
        DateTimeOffset eleven = PowerDownFixtures.Utc(12, 6, 11);
        HappyHourBookings sessions = new();
        CarLoopControlTests.Rig rig = new(nine, realPlans: false, happyHours: sessions);
        rig.Sut.Start();
        rig.PlanSays(AutoAction.SelfUse);
        await rig.PassAtAsync(nine);
        rig.Plans.ClearReceivedCalls();
        rig.Scheduler.ClearReceivedCalls();

        sessions.Set([], [new PowerUpWindow(eleven, eleven.AddHours(1))]);

        TimeSpan untilStart = eleven - nine + TimeSpan.FromSeconds(1);
        for (int i = 0; i < 200 && !rig.Scheduler.ReceivedCalls().Any(c => c.GetArguments().OfType<TimeSpan>().Contains(untilStart)); i++)
        {
            await Task.Delay(10);
        }

        rig.Scheduler.ReceivedCalls().ShouldContain(c => c.GetArguments().OfType<TimeSpan>().Contains(untilStart));
        await rig.Plans.Received().GetPlanAsync(Arg.Any<AutoPlanRequest>(), true);
    }

    [TestMethod]
    public async Task InAJoinedPowerUp_TheControllerChargesTheBattery_AndSaysWhy()
    {
        DateTimeOffset nine = PowerDownFixtures.Utc(12, 6, 9);
        DateTimeOffset eleven = PowerDownFixtures.Utc(12, 6, 11);
        HappyHourBookings sessions = new();
        sessions.Set([], [new PowerUpWindow(eleven, eleven.AddHours(1))]);
        CarLoopControlTests.Rig rig = new(nine, realPlans: true, happyHours: sessions) { Soc = 40 };

        await rig.PassAtAsync(eleven.AddMinutes(5));

        rig.Current.ShouldBe(BatteryState.ForceCharging);
        for (int i = 0; i < 200 && !rig.Posted.ToArray().Any(d => d.Reason.Contains("Power Up 11:00-12:00")); i++)
        {
            await Task.Delay(10);
        }

        rig.Posted.ToArray().ShouldContain(d => d.Reason.Contains("Power Up 11:00-12:00: charging"));
    }
}

/// <summary>The sessions the battery page draws, as they leave the app with the plan.</summary>
[TestClass]
public sealed class OctoplusSessionPublishingTests
{
    private static readonly DateTimeOffset Nine = PowerDownFixtures.Utc(12, 8, 9);
    private static readonly DateTimeOffset Five = PowerDownFixtures.Utc(12, 8, 17);

    private static List<OctoplusSessionDto> LastSent(CarLoopControlTests.Rig rig) => rig.Decisions.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(rig.Decisions.PostPlanAsync))
        .Select(c => (BatteryPlanDto)c.GetArguments()[1]!)
        .ToArray() is { Length: > 0 } sent ? sent[^1].Sessions : [];

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        condition().ShouldBeTrue();
    }

    [TestMethod]
    public async Task SessionsGoOutWithThePlan_WithNoVppEventOrAutoZone_AndAgainWhenTheyChange()
    {
        List<PowerDownSession> downs = [];
        IPowerDownExport powerDown = Substitute.For<IPowerDownExport>();
        powerDown.Sessions.Returns(_ => downs.ToList());
        HappyHourBookings bookings = new();
        CarLoopControlTests.Rig rig = new(Nine, realPlans: false, powerDown, bookings);
        rig.Sut.SetCurrentRules(new BatteryZoneRules());
        rig.Sut.Start();
        await rig.PassAtAsync(Nine);
        LastSent(rig).ShouldBeEmpty();

        downs.Add(PowerDownFixtures.Session(Five));
        powerDown.Changed += Raise.Event<Action>();

        await WaitFor(() => LastSent(rig).Count == 1);
        OctoplusSessionDto offered = LastSent(rig).Single();
        (offered.Kind, offered.PointsPerKwh, offered.Joined).ShouldBe(("powerDown", 144, false));
        offered.Start.ShouldStartWith("2026-12-08T17:00:00");
        offered.End.ShouldStartWith("2026-12-08T18:00:00");

        bookings.Set([new HappyHourWindow(Five.AddDays(5), Five.AddDays(5).AddHours(1))], [new PowerUpWindow(Nine.AddHours(4), Nine.AddHours(5))]);

        await WaitFor(() => LastSent(rig).Count == 3);
        LastSent(rig).Select(s => (s.Kind, s.Joined)).ShouldBe([("powerUp", true), ("powerDown", false), ("happyHour", true)]);
    }
}
