using HomeAssistant.Services.Energy.Auto;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HomeAssistant.Tests;

/// <summary>
/// Replays the past through the Auto planner (owner, 2026-12-01): every half hour it plans from the forecasts as they stood
/// the evening before, the first slots are carried out against what the solar and the house really did, and the cost is
/// compared with the owner's rules and with plain self-use over the same days. Opt-in: set AUTO_REPLAY_INPUT to the
/// JSON written by <c>node tools/ha/solar-backtest.cjs --out file.json</c>, and AUTO_REPLAY_OUTPUT to where the daily
/// results go ({rows, meta}). The car is left out of every strategy (Octopus plans it); prices are Intelligent Octopus Go's
/// as of 2026-12-01 throughout (7.6p 23:30–05:30, 35.6p otherwise, 12p export), so the strategies are compared on equal
/// terms rather than against the bills actually paid.
/// </summary>
[TestClass]
[TestCategory("Replay")]
public sealed class AutoReplay
{
    /// <summary>AUTO_REPLAY_SOLAR_MARGIN and AUTO_REPLAY_LOAD_MARGIN override the planner's margins, to compare.</summary>
    /// <summary>
    /// AUTO_REPLAY_BAND=1 gives the owner's battery the soft target's band (Never below 15%, target 20%), as an Auto zone with the defaults
    /// has it (2026-12-16); without it the target is the floor, as the replay always had it.
    /// </summary>
    private static readonly bool Band = Environment.GetEnvironmentVariable("AUTO_REPLAY_BAND") == "1";

    private static readonly AutoBattery Battery = new(20.4, Band ? 20.4 * 0.15 : 4.08, 5, 8, 3.68,
        TargetKwh: Band ? 4.08 : 0,
        SolarMargin: Setting("AUTO_REPLAY_SOLAR_MARGIN", AutoPlanner.SolarMargin),
        LoadMargin: Setting("AUTO_REPLAY_LOAD_MARGIN", AutoPlanner.LoadMargin),
        NoArbitrageAllDay: Environment.GetEnvironmentVariable("AUTO_REPLAY_NO_ARBITRAGE_ALL_DAY") == "1",
        WearPencePerKwh: Setting("AUTO_REPLAY_WEAR", AutoPlanner.WearPencePerKwh));

    private static double Setting(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value) ? value : fallback;

    /// <param name="SolarForecast">The solar model on the day-ahead sunlight forecast (issued the evening before).</param>
    /// <param name="SolarLatest">The solar model on the latest sunlight forecast for each hour (issued within hours of it).</param>
    private sealed record Day(DateOnly Date, double[] Solar, double[] Use, double[] SolarForecast, double[] UseForecast, double[] SolarLatest);

    /// <summary>What the planner knows: the day-ahead forecast; that plus the latest forecast for the next 6 hours (the
    /// app's hourly refresh); or what really happened.</summary>
    private enum Knowledge
    {
        DayAhead,
        Refreshed,
        Actual
    }

    /// <summary>How far ahead the refreshed strategy uses the latest forecast.</summary>
    private static readonly TimeSpan RefreshedAhead = TimeSpan.FromHours(6);

    private sealed class Totals
    {
        public double Cost, Import, Export, Clipped, Discharged;

        public void Add((AutoAction Action, double SocEnd, double Import, double Export, double Clipped, double CostPence) step, double socBefore)
        {
            Discharged += Math.Max(0, socBefore - step.SocEnd);
            Cost += step.CostPence;
            Import += step.Import;
            Export += step.Export;
            Clipped += step.Clipped;
        }
    }

    [TestMethod]
    public void ReplayThePast()
    {
        string? input = Environment.GetEnvironmentVariable("AUTO_REPLAY_INPUT");
        if (string.IsNullOrEmpty(input) || !File.Exists(input))
        {
            Assert.Inconclusive("Set AUTO_REPLAY_INPUT to the backtest's --out file to run the replay");
            return;
        }

        List<Day> days = Load(input);
        Dictionary<DateOnly, Day> byDate = days.ToDictionary(d => d.Date);
        double socRules = 6, socSelf = 6, socAuto = 6, socPerfect = 6, socRefreshed = 6;
        AutoAction lastAuto = AutoAction.SelfUse, lastPerfect = AutoAction.SelfUse, lastRefreshed = AutoAction.SelfUse;
        bool withRefreshed = Environment.GetEnvironmentVariable("AUTO_REPLAY_REFRESHED") == "1";
        List<Dictionary<string, object>> rows = [];

        // Self-tuning forecasts (owner, 2026-12-02): AUTO_REPLAY_TUNING=1 adds a "tuned" strategy beside "auto", with its own
        // charge, planning from the same day-ahead forecasts but through the factors ForecastTuning has worked out from the
        // days before (the real tuner, adjusted once a day, nothing from the day itself). AUTO_REPLAY_TUNING_BIAS overrides the
        // use safety bias, to compare.
        bool withTuning = Environment.GetEnvironmentVariable("AUTO_REPLAY_TUNING") == "1";
        double useBias = Setting("AUTO_REPLAY_TUNING_BIAS", ForecastTuning.UseSafetyBias);
        double socTuned = 6;
        AutoAction lastTuned = AutoAction.SelfUse;
        ForecastFactors adjusted = ForecastFactors.Constants;
        ForecastFactors factors = adjusted;
        // AUTO_REPLAY_TUNING_PARTS=use or solar applies only that half of the tuning (the other stays at its constant), to see which one matters.
        string parts = Environment.GetEnvironmentVariable("AUTO_REPLAY_TUNING_PARTS") ?? "both";
        List<TunedDay> window = [];

        foreach (Day day in days)
        {
            Totals rules = new(), self = new(), auto = new(), perfect = new(), refreshed = new(), tuned = new();
            for (int half = 0; half < 48; half++)
            {
                DateTimeOffset at = new DateTimeOffset(day.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddMinutes(30 * half);
                AutoSlot actual = SlotAt(byDate, at, Knowledge.Actual, at, new SlotRule.Free());

                (AutoAction, double, double, double, double, double) r = AutoPlanner.Execute(actual with { Rule = OwnersRule(30 * half) }, Battery, socRules, AutoAction.SelfUse);
                rules.Add(r, socRules);
                socRules = r.Item2;

                (AutoAction, double, double, double, double, double) s = AutoPlanner.Execute(actual with { Rule = new SlotRule.SelfUseOnly() }, Battery, socSelf, AutoAction.SelfUse);
                self.Add(s, socSelf);
                socSelf = s.Item2;

                // Re-plan every half hour from the real charge, as the app does on its passes.
                lastAuto = PlanFrom(byDate, at, socAuto, lastAuto, Knowledge.DayAhead);
                lastPerfect = PlanFrom(byDate, at, socPerfect, lastPerfect, Knowledge.Actual);
                if (withRefreshed)
                {
                    lastRefreshed = PlanFrom(byDate, at, socRefreshed, lastRefreshed, Knowledge.Refreshed);
                    (AutoAction, double, double, double, double, double) f = AutoPlanner.Execute(actual, Battery, socRefreshed, lastRefreshed);
                    refreshed.Add(f, socRefreshed);
                    socRefreshed = f.Item2;
                }

                if (withTuning)
                {
                    AutoBattery tunedBattery = Battery with { LoadMargin = factors.Use };
                    lastTuned = PlanFrom(byDate, at, socTuned, lastTuned, Knowledge.DayAhead, tunedBattery, factors);
                    (AutoAction, double, double, double, double, double) t = AutoPlanner.Execute(actual, tunedBattery, socTuned, lastTuned);
                    tuned.Add(t, socTuned);
                    socTuned = t.Item2;
                }

                (AutoAction, double, double, double, double, double) a = AutoPlanner.Execute(actual, Battery, socAuto, lastAuto);
                auto.Add(a, socAuto);
                socAuto = a.Item2;
                (AutoAction, double, double, double, double, double) p = AutoPlanner.Execute(actual, Battery, socPerfect, lastPerfect);
                perfect.Add(p, socPerfect);
                socPerfect = p.Item2;
            }

            if (withTuning)
            {
                // The day is over: measure it and take at most one step, as the app does the next morning.
                window = ForecastTuning.Window([.. window, new TunedDay
                {
                    Date = day.Date.ToString("yyyy-MM-dd"), ForecastSolar = day.SolarForecast, ForecastUse = day.UseForecast,
                    ActualSolar = day.Solar, ActualUse = day.Use, UseUsable = true,
                }]);
                adjusted = ForecastTuning.Adjust(adjusted, window, useBias).Next;
                factors = parts switch
                {
                    "use" => adjusted with { SolarSunny = ForecastFactors.Constants.SolarSunny, SolarDull = ForecastFactors.Constants.SolarDull, SunnyAboveKwh = 0 },
                    "solar" => adjusted with { Use = ForecastFactors.Constants.Use },
                    _ => adjusted,
                };
            }

            rows.Add(new Dictionary<string, object>
            {
                ["tunedCost"] = Math.Round(tuned.Cost, 1), ["tunedClipped"] = Math.Round(tuned.Clipped, 2),
                ["tunedUse"] = factors.Use, ["tunedSolarSunny"] = factors.SolarSunny, ["tunedSolarDull"] = factors.SolarDull,
                ["date"] = day.Date.ToString("yyyy-MM-dd"),
                ["solar"] = Math.Round(day.Solar.Sum(), 2),
                ["use"] = Math.Round(day.Use.Sum(), 2),
                ["rulesCost"] = Math.Round(rules.Cost, 1), ["selfUseCost"] = Math.Round(self.Cost, 1),
                ["autoCost"] = Math.Round(auto.Cost, 1), ["perfectCost"] = Math.Round(perfect.Cost, 1),
                ["rulesClipped"] = Math.Round(rules.Clipped, 2), ["autoClipped"] = Math.Round(auto.Clipped, 2), ["selfUseClipped"] = Math.Round(self.Clipped, 2),
                ["perfectClipped"] = Math.Round(perfect.Clipped, 2),
                ["refreshedCost"] = Math.Round(refreshed.Cost, 1), ["refreshedClipped"] = Math.Round(refreshed.Clipped, 2),
                ["rulesImport"] = Math.Round(rules.Import, 2), ["autoImport"] = Math.Round(auto.Import, 2),
                ["rulesExport"] = Math.Round(rules.Export, 2), ["autoExport"] = Math.Round(auto.Export, 2),
                ["rulesDischarged"] = Math.Round(rules.Discharged, 2), ["autoDischarged"] = Math.Round(auto.Discharged, 2),
                ["rulesSocEnd"] = Math.Round(socRules / Battery.CapacityKwh * 100, 1), ["autoSocEnd"] = Math.Round(socAuto / Battery.CapacityKwh * 100, 1),
            });
        }

        string? output = Environment.GetEnvironmentVariable("AUTO_REPLAY_OUTPUT");
        if (!string.IsNullOrEmpty(output))
        {
            string source = File.Exists(SourcePath()) ? File.ReadAllText(SourcePath()) : "AutoReplay.cs";
            object meta = new object[]
            {
                new { label = "AutoReplay.cs", value = source, type = "code", lang = "csharp" },
                new { label = "Input", value = "solar-backtest.cjs --out: hourly actual solar and use (car excluded), the day-ahead solar forecast and the use forecast" },
            };
            File.WriteAllText(output, JsonSerializer.Serialize(new { rows, meta }));
        }

        double Sum(string key) => rows.Sum(r => Convert.ToDouble(r[key]));
        Console.WriteLine($"{rows.Count} days. Cost £: rules {Sum("rulesCost") / 100:F2}, self-use {Sum("selfUseCost") / 100:F2}, " +
            $"auto {Sum("autoCost") / 100:F2}, auto with perfect forecasts {Sum("perfectCost") / 100:F2}. " +
            $"Solar lost kWh: rules {Sum("rulesClipped"):F1}, auto {Sum("autoClipped"):F1}, perfect {Sum("perfectClipped"):F1}. " +
            $"Battery cycles: rules {Sum("rulesDischarged") / Battery.CapacityKwh:F0}, auto {Sum("autoDischarged") / Battery.CapacityKwh:F0}" +
            (withRefreshed ? $". Refreshed hourly: cost £{Sum("refreshedCost") / 100:F2}, solar lost {Sum("refreshedClipped"):F1} kWh" : string.Empty) +
            (withTuning ? $". Tuned (use bias {useBias:F2}): cost £{Sum("tunedCost") / 100:F2}, solar lost {Sum("tunedClipped"):F1} kWh, " +
                $"final factors use {factors.Use:F2}, solar sunny {factors.SolarSunny:F2} dull {factors.SolarDull:F2}" : string.Empty));
    }

    /// <summary>
    /// Opt-in (AUTO_REPLAY_INPUT and AUTO_SAMPLE_OUTPUT): one real plan, from 15:00 on the last day in the input at 60%,
    /// written as the battery-plan slots, for seeding a local copy of the site to see how a plan is drawn.
    /// </summary>
    [TestMethod]
    public void WriteSamplePlan()
    {
        string? input = Environment.GetEnvironmentVariable("AUTO_REPLAY_INPUT");
        string? output = Environment.GetEnvironmentVariable("AUTO_SAMPLE_OUTPUT");
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(output) || !File.Exists(input))
        {
            Assert.Inconclusive("Set AUTO_REPLAY_INPUT and AUTO_SAMPLE_OUTPUT to write a sample plan");
            return;
        }

        Dictionary<DateOnly, Day> byDate = Load(input).ToDictionary(d => d.Date);
        DateOnly last = byDate.Keys.Max();
        DateTimeOffset at = new DateTimeOffset(last.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero);
        List<AutoSlot> slots = [];
        for (DateTimeOffset t = at; t < at.AddHours(33); t = t.AddMinutes(30))
        {
            slots.Add(SlotAt(byDate, t, Knowledge.DayAhead, at, new SlotRule.Free()));
        }

        AutoPlan plan = AutoPlanner.Plan(slots, Battery, Battery.CapacityKwh * 0.6, AutoAction.SelfUse);
        var rows = plan.Slots.Select(s => new
        {
            at = s.Start.UtcDateTime.ToString("O"), hours = s.Hours,
            action = s.Action switch { AutoAction.Charge => "charge", AutoAction.Hold => "hold", AutoAction.Export => "export", AutoAction.FeedIn => "feedIn", _ => "selfUse" },
            socPercent = Math.Round(s.SocEndKwh / Battery.CapacityKwh * 100, 1), solarKwh = Math.Round(s.SolarKwh, 3), loadKwh = Math.Round(s.LoadKwh, 3),
            importKwh = Math.Round(s.ImportKwh, 3), exportKwh = Math.Round(s.ExportKwh, 3), clippedKwh = Math.Round(s.ClippedKwh, 3), reason = s.Reason,
        });
        File.WriteAllText(output, JsonSerializer.Serialize(new { from = at.UtcDateTime.ToString("O"), slots = rows }));
    }

    /// <summary>
    /// Opt-in (AUTO_REPLAY_INPUT and AUTO_TRACE_DAY=yyyy-MM-dd): replays with perfect forecasts up to that day and prints
    /// every half hour from 18:00 the evening before, to see why solar was lost even when the weather was known.
    /// </summary>
    [TestMethod]
    public void TracePerfectDay()
    {
        string? input = Environment.GetEnvironmentVariable("AUTO_REPLAY_INPUT");
        if (string.IsNullOrEmpty(input) || !File.Exists(input) || !DateOnly.TryParse(Environment.GetEnvironmentVariable("AUTO_TRACE_DAY"), out DateOnly traced))
        {
            Assert.Inconclusive("Set AUTO_REPLAY_INPUT and AUTO_TRACE_DAY to trace a day");
            return;
        }

        Dictionary<DateOnly, Day> byDate = Load(input).ToDictionary(d => d.Date);
        double soc = 6;
        AutoAction last = AutoAction.SelfUse;
        DateTimeOffset start = new DateTimeOffset(byDate.Keys.Min().ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        DateTimeOffset traceFrom = new DateTimeOffset(traced.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddHours(-6);
        DateTimeOffset end = traceFrom.AddHours(30);
        for (DateTimeOffset at = start; at < end; at = at.AddMinutes(30))
        {
            AutoSlot actual = SlotAt(byDate, at, Knowledge.Actual, at, new SlotRule.Free());
            last = PlanFrom(byDate, at, soc, last, Knowledge.Actual);
            (AutoAction action, double socEnd, double import, double export, double clipped, double cost) = AutoPlanner.Execute(actual, Battery, soc, last);
            if (at >= traceFrom)
            {
                Console.WriteLine($"{at:dd HH:mm} {action,-8} soc {soc / Battery.CapacityKwh * 100,5:F1}% → {socEnd / Battery.CapacityKwh * 100,5:F1}%  " +
                    $"solar {actual.SolarKwh,4:F2} use {actual.LoadKwh,4:F2} import {import,4:F2} export {export,4:F2} lost {clipped,4:F2}  {actual.ImportPence:F1}p");
            }

            soc = socEnd;
        }
    }

    // ----- comparing planner rules (2026-12-10): no thin top-ups, and the battery covering the house until the sun is up -----

    /// <param name="HoldTakesSun">Not something the app can do: in a half hour it would hold, a real surplus is let into the battery
    /// (as if a controller watched the live readings and used self-use then), to see what such a controller would be worth.</param>
    /// <param name="MaxPercent">"Aim no higher than" (2026-12-14), as a percentage of the capacity; 100 is no limit.</param>
    private sealed record Variant(string Name, bool LimitTopUps, bool MorningSelfUse, bool HoldTakesSun = false, int MaxPercent = 100);

    private static readonly bool KeepForHouse = Environment.GetEnvironmentVariable("AUTO_REPLAY_KEEP") != "0";

    private sealed class VariantResult
    {
        public double Cost, Import, Export, Clipped, Discharged, DearCharge, SocEnd, Peak, EveningImport;
        public int FullDays, FullDaysOnSunAlone, OverDays, OverDaysOnSunAlone;
        public List<(DateOnly Date, double Cost, double Solar)> Days = [];
    }

    /// <summary>
    /// Opt-in: AUTO_REPLAY_INPUT, with AUTO_REPLAY_COMPARE = go (Intelligent Octopus Go, the owner's battery) or flux
    /// (Octopus Flux), AUTO_REPLAY_BATTERY = kevin for a 15 kWh battery with a 15% floor and 20% target, and
    /// AUTO_REPLAY_KNOWLEDGE = dayahead to plan from the evening-before forecast only (otherwise the next 6 hours are refreshed,
    /// as the app does hourly). Carries each variant out against what really happened and prints one line for each.
    /// </summary>
    [TestMethod]
    public void CompareRules()
    {
        string? input = Environment.GetEnvironmentVariable("AUTO_REPLAY_INPUT");
        string? tariff = Environment.GetEnvironmentVariable("AUTO_REPLAY_COMPARE");
        if (string.IsNullOrEmpty(input) || !File.Exists(input) || string.IsNullOrEmpty(tariff))
        {
            Assert.Inconclusive("Set AUTO_REPLAY_INPUT and AUTO_REPLAY_COMPARE to compare the planner's rules");
            return;
        }

        bool flux = tariff == "flux";
        // Not something the app does: the sun is refused above the level (exported instead), to see what a hard limit would cost.
        bool refuseSun = Environment.GetEnvironmentVariable("AUTO_REPLAY_REFUSE_SUN") == "1";
        AutoBattery battery = Environment.GetEnvironmentVariable("AUTO_REPLAY_BATTERY") == "kevin"
            ? new AutoBattery(15, 2.25, 5, 8, 7.6, TargetKwh: 3)
            : Battery;
        Knowledge knowledge = Environment.GetEnvironmentVariable("AUTO_REPLAY_KNOWLEDGE") == "dayahead" ? Knowledge.DayAhead : Knowledge.Refreshed;
        List<Day> days = Load(input);
        Dictionary<DateOnly, Day> byDate = days.ToDictionary(d => d.Date);

        // The best of the 8 days before (what the app holds), hour by hour: what tells when the sun is up, with nothing from the day itself.
        Dictionary<DateOnly, double[]> best = days.ToDictionary(d => d.Date, d => Enumerable.Range(0, 24)
            .Select(h => Enumerable.Range(1, 8).Select(k => byDate.GetValueOrDefault(d.Date.AddDays(-k))?.Solar[h] ?? 0).Max()).ToArray());

        // AUTO_REPLAY_AIM=1 compares "Aim no higher than" instead (both rules above stay off): AUTO_REPLAY_AIM_LEVELS is a comma list of
        // percentages, default 100,95; the first is the one the others are compared with.
        Variant[] variants = Environment.GetEnvironmentVariable("AUTO_REPLAY_AIM") == "1"
            ? [.. (Environment.GetEnvironmentVariable("AUTO_REPLAY_AIM_LEVELS") ?? "100,95").Split(',')
                .Select(level => new Variant($"aim no higher than {level.Trim()}%", false, Environment.GetEnvironmentVariable("AUTO_REPLAY_MORNING") == "1", false, int.Parse(level.Trim())))]
            :
            [
                new("off", false, false), new("no thin top-ups", true, false), new("morning self-use", false, true), new("both", true, true),
                new("hold takes sun (not buildable as is)", false, false, true), new("both + hold takes sun", true, true, true),
            ];
        VariantResult[] results = new VariantResult[variants.Length];
        System.Threading.Tasks.Parallel.For(0, variants.Length, v =>
        {
            Variant variant = variants[v];
            AutoBattery b = battery with { LimitThinTopUps = variant.LimitTopUps, MaxKwh = variant.MaxPercent < 100 ? battery.CapacityKwh * variant.MaxPercent / 100 : 0 };
            VariantResult total = new();
            double soc = b.CapacityKwh * 0.3;
            AutoAction last = AutoAction.SelfUse;
            foreach (Day day in days)
            {
                double cost = 0;
                double gridCharge = 0;
                for (int half = 0; half < 48; half++)
                {
                    DateTimeOffset at = new DateTimeOffset(day.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddMinutes(30 * half);
                    List<AutoSlot> slots = [];
                    DateTimeOffset end = new DateTimeOffset(day.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(2);
                    for (DateTimeOffset t = at; t < end; t = t.AddMinutes(30))
                    {
                        slots.Add(Priced(SlotAt(byDate, t, knowledge, at, new SlotRule.Free()), flux));
                    }

                    IReadOnlyList<AutoSlot> planned = variant.MorningSelfUse
                        ? AutoPlanner.WithMorningSelfUse(slots, h => best[day.Date][h], TimeZoneInfo.Utc)
                        : slots;
                    PlannedSlot? firstPlanned = AutoPlanner.Plan(planned, b, soc, last).First;
                    last = firstPlanned?.Action ?? AutoAction.SelfUse;

                    AutoSlot first = AutoPlanner.WithTopUpCaps(AutoPlanner.WithHouseReserve(planned, b), b)[0];
                    total.Peak = half == 0 ? soc : Math.Max(total.Peak, soc);

                    // The controller stops a charge at the level the plan gave its slot ("Aim no higher than").
                    double? aimCap = firstPlanned?.AimCapKwh;
                    double? chargeCap = aimCap == null ? first.ChargeCapKwh : Math.Min(aimCap.Value, first.ChargeCapKwh ?? double.MaxValue);
                    AutoSlot actual = Priced(SlotAt(byDate, at, Knowledge.Actual, at, new SlotRule.Free()), flux)
                        with { ChargeCapKwh = chargeCap, RunFromBattery = first.RunFromBattery, KeepForHouseKwh = KeepForHouse ? first.KeepForHouseKwh : 0 };
                    AutoAction carriedOut = variant.HoldTakesSun && last == AutoAction.Hold && actual.SolarKwh > actual.LoadKwh ? AutoAction.SelfUse : last;
                    (AutoAction action, double socEnd, double import, double export, double clipped, double pence) =
                        AutoPlanner.Execute(actual, b, soc, carriedOut);
                    double ceiling = Math.Max(b.MaxKwh, soc);
                    if (refuseSun && b.MaxKwh > 0 && socEnd > ceiling + 1e-6)
                    {
                        // Full to the level part-way through the half hour: the rest of it is a hold, with the sun going to the grid.
                        double part = (ceiling - soc) / (socEnd - soc);
                        (_, double heldEnd, double heldImport, double heldExport, double heldClipped, double heldPence) =
                            AutoPlanner.Execute(actual with { RunFromBattery = false }, b, soc, AutoAction.Hold);
                        heldEnd.ShouldBe(soc, 1e-6);
                        socEnd = ceiling;
                        import = (import * part) + (heldImport * (1 - part));
                        export = (export * part) + (heldExport * (1 - part));
                        clipped = (clipped * part) + (heldClipped * (1 - part));
                        pence = (pence * part) + (heldPence * (1 - part));
                    }

                    if (action == AutoAction.Charge)
                    {
                        gridCharge += Math.Max(0, socEnd - soc);
                    }

                    if (action == AutoAction.Charge && actual.ImportPence > (flux ? 16 : 8))
                    {
                        total.DearCharge += Math.Max(0, socEnd - soc);
                    }

                    if (half is >= 38 or < 4)
                    {
                        total.EveningImport += import;
                    }

                    total.Import += import;
                    total.Export += export;
                    total.Clipped += clipped;
                    total.Discharged += Math.Max(0, soc - socEnd);
                    cost += pence;
                    soc = socEnd;
                }

                if (total.Peak > b.CapacityKwh * 0.985)
                {
                    total.FullDays++;
                    total.FullDaysOnSunAlone += gridCharge < 0.1 ? 1 : 0;
                }

                if (b.MaxKwh > 0 && total.Peak > b.MaxKwh + 0.15)
                {
                    total.OverDays++;
                    total.OverDaysOnSunAlone += gridCharge < 0.1 ? 1 : 0;
                }

                total.Cost += cost;
                total.Days.Add((day.Date, cost, day.Solar.Sum()));
            }

            total.SocEnd = soc;
            results[v] = total;
        });

        // Sunny and dull are the top and bottom third of the days by the solar they really had.
        double[] solar = [.. days.Select(d => d.Solar.Sum()).Order()];
        double dull = solar[solar.Length / 3];
        double sunny = solar[solar.Length * 2 / 3];
        Console.WriteLine($"{days.Count} days, {tariff}, {battery.CapacityKwh} kWh, {knowledge}. Income = exports less imports. " +
            $"Sunny > {sunny:F1} kWh a day, dull < {dull:F1}; cold = November to mid March.");
        for (int v = 0; v < variants.Length; v++)
        {
            VariantResult r = results[v];
            double Gain(Func<(DateOnly Date, double Cost, double Solar), bool> which) =>
                (results[0].Days.Where(which).Sum(d => d.Cost) - r.Days.Where(which).Sum(d => d.Cost)) / 100;
            Console.WriteLine($"RESULT | {variants[v].Name,-38} | income £{-r.Cost / 100,8:F2} | vs off £{(results[0].Cost - r.Cost) / 100,6:F2} " +
                $"(sunny {Gain(d => d.Solar > sunny),6:F2}, dull {Gain(d => d.Solar < dull),6:F2}, cold {Gain(d => d.Date.Month >= 11 || d.Date.Month < 3 || (d.Date.Month == 3 && d.Date.Day <= 15)),6:F2}, December {Gain(d => d.Date.Month == 12),6:F2}) " +
                $"| solar lost {r.Clipped,6:F1} | cycles {r.Discharged / battery.CapacityKwh,4:F0} | import {r.Import,6:F0} export {r.Export,6:F0} | charged above cheapest {r.DearCharge,6:F1} kWh | left at end {r.SocEnd,4:F1} kWh | 19:00-02:00 import {r.EveningImport,5:F0} | days full {r.FullDays} ({r.FullDaysOnSunAlone} with no grid charge) | over the level {r.OverDays} ({r.OverDaysOnSunAlone} with no grid charge)");
        }
    }

    /// <summary>The slot at the tariff compared: Intelligent Octopus Go as it comes, or Flux's three rates by time of day.</summary>
    private static AutoSlot Priced(AutoSlot slot, bool flux) => !flux ? slot : slot.Start.Hour switch
    {
        >= 2 and < 5 => slot with { ImportPence = 15.473, ExportPence = 4.5162 },
        >= 16 and < 19 => slot with { ImportPence = 35.7813, ExportPence = 29.0119 },
        _ => slot with { ImportPence = 25.6271, ExportPence = 10.6377 },
    };

    private static string SourcePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>The owner's rules on 2026-12-01: charge to 100% 23:30–05:30, export to 95% to 08:00, 85% to 18:00, then down to 30% by 23:30.</summary>
    private static SlotRule OwnersRule(int minute)
    {
        double Kwh(double percent) => Battery.CapacityKwh * percent / 100;
        return minute switch
        {
            >= 1410 or < 330 => new SlotRule.ChargeTo(Kwh(100)),
            < 480 => new SlotRule.ExportTo(Kwh(95)),
            < 1080 => new SlotRule.ExportTo(Kwh(85)),
            _ => new SlotRule.ExportTo(Kwh(85 - (55.0 * (minute - 1080) / 330))),
        };
    }

    /// <param name="battery">The battery to plan with: the shared one, or one whose load margin is a tuned use factor.</param>
    /// <param name="factors">Tuned factors, which scale each day's solar by how sunny that day is forecast to be; null leaves solar as forecast.</param>
    private static AutoAction PlanFrom(Dictionary<DateOnly, Day> byDate, DateTimeOffset at, double soc, AutoAction previous, Knowledge knowledge,
        AutoBattery? battery = null, ForecastFactors? factors = null)
    {
        List<AutoSlot> slots = [];
        DateTimeOffset end = new DateTimeOffset(DateOnly.FromDateTime(at.UtcDateTime).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(2);
        for (DateTimeOffset t = at; t < end; t = t.AddMinutes(30))
        {
            slots.Add(SlotAt(byDate, t, knowledge, at, new SlotRule.Free(), factors));
        }

        AutoPlan plan = AutoPlanner.Plan(slots, battery ?? Battery, soc, previous);
        return plan.First?.Action ?? AutoAction.SelfUse;
    }

    /// <param name="plannedAt">When the plan is being made: the refreshed strategy has the latest forecast only for the next 6 hours from then.</param>
    private static AutoSlot SlotAt(Dictionary<DateOnly, Day> byDate, DateTimeOffset at, Knowledge knowledge, DateTimeOffset plannedAt, SlotRule rule,
        ForecastFactors? factors = null)
    {
        DateOnly date = DateOnly.FromDateTime(at.UtcDateTime);
        Day? day = byDate.GetValueOrDefault(date) ?? byDate.GetValueOrDefault(date.AddDays(-1));
        int minute = at.Hour * 60 + at.Minute;
        bool cheap = minute >= 1410 || minute < 330;
        double[]? solarSeries = day == null ? null : knowledge switch
        {
            Knowledge.Actual => day.Solar,
            Knowledge.Refreshed when at - plannedAt < RefreshedAhead => day.SolarLatest,
            _ => day.SolarForecast,
        };
        double solar = solarSeries == null ? 0 : solarSeries[at.Hour] / 2;
        if (factors != null && solarSeries != null)
        {
            // As the app does when it builds slots: by how sunny the slot's day is forecast to be (its raw daily total).
            solar *= factors.SolarFor(solarSeries.Sum());
        }

        double use = day == null ? 0.3 : (knowledge == Knowledge.Actual ? day.Use : day.UseForecast)[at.Hour] / 2;
        return new AutoSlot(at, 0.5, cheap ? 7.6 : 35.6, 12, solar, use, false, false, rule);
    }

    private static List<Day> Load(string path)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        List<Day> days = [];
        foreach (JsonProperty p in doc.RootElement.GetProperty("hourly").EnumerateObject())
        {
            JsonElement h = p.Value;
            double[] Read(JsonElement e) => [.. e.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0)];
            days.Add(new Day(DateOnly.Parse(p.Name), Read(h.GetProperty("solarActual")), Read(h.GetProperty("useActualExCar")),
                Read(h.GetProperty("solar").GetProperty("radiation")), Read(h.GetProperty("usePredictedExCar")),
                Read(h.GetProperty("solar").GetProperty("perfect"))));
        }

        return [.. days.OrderBy(d => d.Date)];
    }
}
