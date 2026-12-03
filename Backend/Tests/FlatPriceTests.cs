using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>The Auto planner on genuinely flat prices (a Flexible-like tariff, or a Flux gap day): it must not buy from the grid just to store it.</summary>
[TestClass]
public sealed class FlatPriceTests
{
    private static readonly AutoBattery Battery = new(20.4, 4.08, 5, 8, 3.68);
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private static List<AutoSlot> Flat(int halfHours, double import = 25.6, double export = 10.6, double load = 0.5, double solar = 0) =>
        Enumerable.Range(0, halfHours)
            .Select(i => new AutoSlot(Start.AddMinutes(30 * i), 0.5, import, export, solar, load, false, false, new SlotRule.Free()))
            .ToList();

    /// <summary>A flat day with 1.5 kWh of solar in each half hour from 09:00 to 17:00 (a mild December day, well above the house's use).</summary>
    private static List<AutoSlot> SunnyFlatDay(double load = 0.5, int halfHours = 48) =>
        Flat(halfHours, load: load).Select((s, i) => s with { SolarKwh = i % 48 is >= 18 and < 34 ? 1.5 : 0 }).ToList();

    private static int Count(AutoPlan plan, AutoAction action) => plan.Slots.Count(s => s.Action == action);

    [TestMethod]
    public void OnFlatPrices_ABatteryWithChargeUsesItForTheHouse_InsteadOfHoldingIt()
    {
        // 14 kWh, no sun, import 25.6p for two days. Using a stored kWh saves 0.95 x 25.6 = 24.3p; before 2026-12-03 the plan valued a
        // kWh left at the end at 26.7p (the price over the charging efficiency), so it held all 14 kWh to the end while the house
        // imported at 25.6p: 26 kWh imported, 676p, against 17 kWh and 435p once it is used.
        List<AutoSlot> slots = Flat(48);
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 14, AutoAction.SelfUse);

        Count(plan, AutoAction.Hold).ShouldBe(0);
        Count(plan, AutoAction.Charge).ShouldBe(0);
        plan.Slots[^1].SocEndKwh.ShouldBeLessThan(Battery.FloorKwh + 0.2);
        plan.Slots.Sum(s => s.ImportKwh).ShouldBeLessThan(18);
    }

    [TestMethod]
    public void OnFlatPrices_TheBatteryStaysAtTheFloorWithoutPretendingToExport()
    {
        // Once the charge is used the battery sits at its floor. With the 0.1 kWh grid rounding up the floor, the plan used to
        // call that "Exporting at 10.6p" for the whole of the next day.
        AutoPlan plan = AutoPlanner.Plan(Flat(96), Battery, 14, AutoAction.SelfUse);

        Count(plan, AutoAction.Export).ShouldBe(0);
        plan.Slots.Skip(40).ShouldAllBe(s => s.Action == AutoAction.SelfUse);
    }

    [TestMethod]
    public void OnFlatPrices_NeverBuysFromTheGridJustToStoreIt()
    {
        // Charging at 25.6p to use at 25.6p loses a fifth of it in the round trip, so it is never worth doing without a cheaper
        // price or a payer ahead. Before 2026-12-03 a sunny day at 1.1x use charged 1.6 kWh from the grid at 16:30, then held full
        // through the evening.
        foreach (int halfHours in new[] { 48, 96, 150 })
        {
            foreach (double load in new[] { 0.2, 0.5, 1.0 })
            {
                foreach (bool sunny in new[] { false, true })
                {
                    foreach (double start in new[] { 4.08, 8, 12, 16, 20.4 })
                    {
                        List<AutoSlot> slots = sunny ? SunnyFlatDay(load, halfHours) : Flat(halfHours, load: load);
                        AutoPlan plan = AutoPlanner.Plan(slots, Battery, start, AutoAction.SelfUse);
                        string where = $"{halfHours} slots, load {load}, sunny {sunny}, start {start}";

                        plan.Slots.Where(s => s.Action == AutoAction.Charge).Sum(s => s.ImportKwh).ShouldBe(0, 0.01, where);

                        // A hold is only the same as self-use when the battery is full and the sun is more than the house needs: it never
                        // keeps charge while the house imports.
                        plan.Slots.Where(s => s.Action == AutoAction.Hold).ShouldAllBe(s => s.ImportKwh < 0.01 && s.SocStartKwh > Battery.CapacityKwh - 0.2, where);
                    }
                }
            }
        }
    }

    [TestMethod]
    public void OnAFlatSunnyDay_TheEveningRunsOnTheBatteryNotOnTheGrid()
    {
        // Start at the floor, sun from 09:00 to 17:00. The sun fills the battery and the evening should draw on it.
        List<AutoSlot> slots = SunnyFlatDay();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08, AutoAction.SelfUse);

        double evening = plan.Slots.Skip(36).Sum(s => s.ImportKwh);
        evening.ShouldBeLessThan(2);
        plan.Slots[^1].SocEndKwh.ShouldBeLessThan(plan.Slots[33].SocEndKwh - 5);
    }

    [TestMethod]
    public void WhatALeftOverKwhIsWorth_IsWhatUsingItSaves_NeverMoreThanThat()
    {
        // The end value must be below what the kWh saves when the house uses it, or keeping charge beats using it.
        foreach (double price in new[] { 7.6, 15.5, 25.6, 35.6 })
        {
            List<AutoSlot> slots = Flat(4, import: price);
            double saved = price * Battery.DischargeEfficiency;
            AutoPlanner.TerminalPencePerKwh(slots, Battery).ShouldBeLessThan(saved);
            AutoPlanner.TerminalPencePerKwh(slots, Battery).ShouldBeGreaterThan(saved - 0.5);
            AutoPlanner.TerminalPencePerKwh(slots, Battery).ShouldBeLessThan(price / Battery.ChargeEfficiency);
        }
    }

    // ===== The tariffs the fix must leave alone =====

    private static List<AutoSlot> FluxDay(int days = 2, double startKwhSolar = 0)
    {
        List<AutoSlot> slots = [];
        for (int i = 0; i < 48 * days; i++)
        {
            int minute = i % 48 * 30;
            bool night = minute is >= 2 * 60 and < 5 * 60;
            bool peak = minute is >= 16 * 60 and < 19 * 60;
            slots.Add(new AutoSlot(Start.AddMinutes(30 * i), 0.5, night ? 15.5 : peak ? 35.8 : 25.6, night ? 4.5 : peak ? 29 : 10.6, startKwhSolar, 0.5,
                false, false, new SlotRule.Free()));
        }

        return slots;
    }

    [TestMethod]
    public void OnFlux_TheCheapWindowStillChargesForThePeak_AndThePeakStillUsesIt()
    {
        // Flux: 15.5p 02:00-05:00, 35.8p 16:00-19:00, 25.6p otherwise (export 4.5p / 29p / 10.6p). Starting at the floor at 00:00.
        AutoPlan plan = AutoPlanner.Plan(FluxDay(), Battery, 4.08, AutoAction.SelfUse);

        plan.Slots.Skip(4).Take(6).Count(s => s.Action == AutoAction.Charge).ShouldBeGreaterThan(2);
        plan.Slots[31].SocEndKwh.ShouldBeGreaterThan(10); // 15:30: still holding the night's charge for 16:00.
        plan.Slots.Skip(32).Take(6).Count(s => s.Action == AutoAction.Hold || s.Action == AutoAction.Charge).ShouldBe(0); // 16:00-19:00: spending it.
        plan.Slots.Skip(32).Take(6).Sum(s => s.ImportKwh).ShouldBeLessThan(0.5);
    }

    [TestMethod]
    public void OnIntelligentGo_TheNightStillChargesAndTheDayStillUsesIt()
    {
        List<AutoSlot> slots = Enumerable.Range(0, 96).Select(i =>
        {
            int minute = i % 48 * 30;
            bool cheap = minute >= 23 * 60 + 30 || minute < 5 * 60 + 30;
            return new AutoSlot(Start.AddMinutes(30 * i), 0.5, cheap ? 7.6 : 35.6, 12, 0, 0.5, false, false, new SlotRule.Free());
        }).ToList();
        AutoPlan plan = AutoPlanner.Plan(slots, Battery, 4.08, AutoAction.SelfUse);

        plan.Slots.Take(11).Count(s => s.Action == AutoAction.Charge).ShouldBeGreaterThan(5);
        Count(plan, AutoAction.Hold).ShouldBe(0);
        plan.Slots.Skip(11).Take(35).Sum(s => s.ImportKwh).ShouldBeLessThan(4);
    }
}
