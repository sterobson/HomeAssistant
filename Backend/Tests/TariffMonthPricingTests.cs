using HomeAssistant.apps.Energy.Octopus;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Tariffs;
using Shouldly;

namespace HomeAssistant.Tests;

/// <summary>
/// The month laid out in real time (a stored hour is keyed by local date and hour, so a clock change must neither lose nor invent
/// hours), pricing by half hour and by UTC instant, standing charges, and the replay against a hand-checked day. Uses the real
/// Europe/London zone: the shared FakeTimeProvider is GMT only and can never show a clock-change bug.
/// </summary>
[TestClass]
public sealed class TariffMonthPricingTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal);

    private static OctopusTariffRate Rate(double pence, string from, string? to = null) => new()
    {
        ValueIncVat = (decimal)pence,
        ValidFrom = DateTime.Parse(from, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
        ValidTo = to == null ? null : DateTime.Parse(to, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
    };

    private static HistoryHour Hour(DateOnly date, int hour, double grid = 0, double solar = 0, double house = 0, double importCost = 0, double exportCost = 0) =>
        new(date, hour, grid, 0, solar, house, importCost, exportCost);

    /// <summary>Every hour of every day of the month, optionally skipping some.</summary>
    private static List<HistoryHour> FullMonth(string month, Func<DateOnly, int, bool>? skip = null, double house = 0.5)
    {
        DateOnly first = DateOnly.Parse(month + "-01");
        List<HistoryHour> hours = [];
        for (DateOnly d = first; d < first.AddMonths(1); d = d.AddDays(1))
        {
            for (int h = 0; h < 24; h++)
            {
                if (skip == null || !skip(d, h))
                {
                    hours.Add(Hour(d, h, grid: house, house: house));
                }
            }
        }

        return hours;
    }

    // ----- Data quality: missing hours are counted and never filled -----

    [TestMethod]
    public void AFullMonthWithoutAClockChange_HasEveryHour()
    {
        MonthInputs month = TariffMonth.Build("2026-11", London, FullMonth("2026-11"));

        month.Quality.ExpectedHours.ShouldBe(720);
        month.Quality.CoveredHours.ShouldBe(720);
        month.Quality.MissingHours.ShouldBe(0);
        month.Quality.DaysComplete.ShouldBe(30);
        month.Slots.Count.ShouldBe(1440);
        month.Slots[0].Start.ShouldBe(Utc("2026-11-01T00:00:00Z"));
        month.Slots[^1].Start.ShouldBe(Utc("2026-11-30T23:30:00Z"));
    }

    [TestMethod]
    public void MissingHours_AreCountedPerDay_AndLeftOut_NeverFilled()
    {
        MonthInputs month = TariffMonth.Build("2026-11", London, FullMonth("2026-11", (d, h) =>
            (d.Day == 5 && h is >= 3 and <= 5) || d.Day == 9 || (d.Day == 12 && h == 23)));

        month.Quality.MissingHours.ShouldBe(3 + 24 + 1);
        month.Quality.CoveredHours.ShouldBe(720 - 28);
        month.Quality.DaysComplete.ShouldBe(27);
        month.Quality.DaysPartial.ShouldBe(2);
        month.Quality.DaysEmpty.ShouldBe(1);
        month.Quality.MissingDays.Select(d => (d.Date, d.MissingHours)).ShouldBe([("2026-11-05", 3), ("2026-11-09", 24), ("2026-11-12", 1)]);
        month.Slots.Count.ShouldBe((720 - 28) * 2);
        month.Slots.Any(s => s.LocalDate == new DateOnly(2026, 11, 9)).ShouldBeFalse();
        month.Slots.Any(s => s.Start == Utc("2026-11-05T04:00:00Z")).ShouldBeFalse();
    }

    [TestMethod]
    public void TheDayTheClocksGoBack_HasTwentyFiveHours_AndTheRepeatedHourHasOnlyOneStoredRow()
    {
        // 25 October 2026: 02:00 BST becomes 01:00 GMT. October is 745 real hours. The hourly push writes 24 rows for the day (local hours 0-23),
        // and the row for hour 1 is the second 01:00 (standard time), so the first one is not covered by any row.
        MonthInputs month = TariffMonth.Build("2026-10", London, FullMonth("2026-10"));

        month.Quality.ExpectedHours.ShouldBe(745);
        month.Quality.CoveredHours.ShouldBe(744);
        month.Quality.MissingHours.ShouldBe(1);
        month.Quality.MissingDays.Select(d => d.Date).ShouldBe(["2026-10-25"]);
        month.Quality.DaysPartial.ShouldBe(1);
        month.Slots.Any(s => s.Start == Utc("2026-10-25T00:00:00Z")).ShouldBeFalse(); // the first 01:00-02:00 BST
        month.Slots.Any(s => s.Start == Utc("2026-10-25T01:00:00Z")).ShouldBeTrue(); // the second, 01:00-02:00 GMT
        month.Slots.Any(s => s.Start == Utc("2026-10-24T23:00:00Z")).ShouldBeTrue(); // local midnight, still BST
    }

    [TestMethod]
    public void TheDayTheClocksGoForward_HasTwentyThreeHours_AndNothingIsMissing()
    {
        // 29 March 2026: 01:00 GMT becomes 02:00 BST. March is 743 real hours. There is no local 01:00, so no row for it, and none is wanted.
        MonthInputs month = TariffMonth.Build("2026-03", London, FullMonth("2026-03", (d, h) => d.Day == 29 && h == 1));

        month.Quality.ExpectedHours.ShouldBe(743);
        month.Quality.CoveredHours.ShouldBe(743);
        month.Quality.MissingHours.ShouldBe(0);
        month.Quality.DaysComplete.ShouldBe(31);
        month.Slots.Count.ShouldBe(743 * 2);
        month.Slots.Select(s => s.Start).Distinct().Count().ShouldBe(743 * 2);
    }

    [TestMethod]
    public void ARowForTheSkippedHour_IsIgnored_NotCountedTwice()
    {
        List<HistoryHour> hours = FullMonth("2026-03");

        MonthInputs month = TariffMonth.Build("2026-03", London, hours); // the helper wrote hour 1 on the 29th too

        month.Quality.CoveredHours.ShouldBe(743);
        month.Slots.Count.ShouldBe(743 * 2);
    }

    [TestMethod]
    public void AnHourOverThreeKilowattHours_IsTakenToBeTheCar_AndKeptInTheHouse()
    {
        List<HistoryHour> hours = [Hour(new DateOnly(2026, 11, 1), 2, grid: 7.2, house: 7.2), Hour(new DateOnly(2026, 11, 1), 3, grid: 1, house: 1)];

        MonthInputs month = TariffMonth.Build("2026-11", London, hours);

        month.Quality.CarHours.ShouldBe(1);
        month.Quality.CarKwh.ShouldBe(6.6, 0.001); // 7.2 less the 0.6 the house itself uses
        month.Slots.Where(s => s.CarKwh > 0).Sum(s => s.CarKwh).ShouldBe(6.6, 0.001);
        month.Slots.Sum(s => s.HouseKwh).ShouldBe(8.2, 0.001);
    }

    // ----- Pricing -----

    [TestMethod]
    public void HalfHours_ArePricedByTheInstantTheyStartAt_AcrossTheClockChange()
    {
        // The two real hours that both read 01:xx on 25 October 2026 sit either side of 01:00Z; the rate changes there (a Go-like night window of
        // 00:30-05:30 local: 23:30Z-04:30Z in BST on the 24th, then 00:30Z-05:30Z in GMT on the 25th).
        RateSeries import = new([
            Rate(33, "2026-10-01T00:00:00Z", "2026-10-24T23:30:00Z"),
            Rate(9.4, "2026-10-24T23:30:00Z", "2026-10-25T04:30:00Z"),
            Rate(33, "2026-10-25T04:30:00Z", "2026-10-26T00:30:00Z"),
            Rate(9.4, "2026-10-26T00:30:00Z", "2026-10-26T05:30:00Z"),
            Rate(33, "2026-10-26T05:30:00Z", null),
        ]);
        PricedTariff tariff = Tariff(import);
        DateTimeOffset[] starts =
        [
            Utc("2026-10-24T23:00:00Z"), Utc("2026-10-24T23:30:00Z"), Utc("2026-10-25T00:00:00Z"), Utc("2026-10-25T01:00:00Z"), Utc("2026-10-25T04:00:00Z"), Utc("2026-10-25T04:30:00Z"),
        ];
        List<MonthSlot> slots = [.. starts.Select(s => new MonthSlot(s, new DateOnly(2026, 10, 25), 1, 0, 1, 0, 0, 0))];

        double[] rates = TariffPricing.ImportRates(slots, tariff, DispatchBilling.None, Utc("2026-10-01T00:00:00Z"), Utc("2026-11-01T00:00:00Z"));

        rates.ShouldBe([33, 9.4, 9.4, 9.4, 9.4, 33]);
    }

    private static PricedTariff Tariff(RateSeries import, double exportPence = 12, double standingPence = 60) => new(
        new TariffRates("E-1R-TEST-F", import, new RateSeries([Rate(standingPence, "2026-01-01T00:00:00Z")])),
        new TariffRates("E-1R-OUTGOING-F", new RateSeries([Rate(exportPence, "2026-01-01T00:00:00Z")]), new RateSeries([Rate(0, "2026-01-01T00:00:00Z")])));

    [TestMethod]
    public void StandingCharge_IsAddedForEveryDayOfTheMonth_AtTheRateInForceThatDay()
    {
        // 31 days of October; the charge goes from 60p to 62p from local midnight on the 15th (23:00Z on the 14th, BST). No data at all: it still counts.
        MonthInputs month = TariffMonth.Build("2026-10", London, []);
        RateSeries standing = new([Rate(60, "2026-01-01T00:00:00Z", "2026-10-14T23:00:00Z"), Rate(62, "2026-10-14T23:00:00Z")]);

        double total = TariffPricing.AddStanding(month, standing, London, []);

        total.ShouldBe((14 * 60) + (17 * 62));
    }

    [TestMethod]
    public void RepricedCost_IsHandCheckedForOneDay_StandingChargeAndAllDaysIncluded()
    {
        // 1 Nov 2026: hour 2 imports 2 kWh, hour 14 exports 1 kWh. Flat 30p in, 10p out, 50p a day for 30 days.
        List<HistoryHour> hours = [Hour(new DateOnly(2026, 11, 1), 2, grid: 2, house: 2), Hour(new DateOnly(2026, 11, 1), 14, grid: -1, solar: 1.5, house: 0.5)];
        MonthInputs month = TariffMonth.Build("2026-11", London, hours);
        PricedTariff tariff = Tariff(new RateSeries([Rate(30, "2026-01-01T00:00:00Z")]), exportPence: 10, standingPence: 50);

        RepriceResult result = TariffPricing.Reprice(month, tariff, DispatchBilling.None, London);

        result.Cost.ImportKwh.ShouldBe(2);
        result.Cost.ExportKwh.ShouldBe(1);
        result.Cost.ImportPence.ShouldBe(60);
        result.Cost.ExportPence.ShouldBe(10);
        result.Cost.StandingPence.ShouldBe(30 * 50);
        result.Cost.TotalPence.ShouldBe(60 - 10 + 1500);
        result.DailyPence.Keys.ShouldBe([new DateOnly(2026, 11, 1)]);
        result.DailyPence[new DateOnly(2026, 11, 1)].ShouldBe(60 - 10 + 50);
        month.Quality.MissingHours.ShouldBe(720 - 2);
    }

    [TestMethod]
    public void AnImportThatCostLittle_IsPricedAtTheNightRate_OnIntelligentGo_OnlyWhenItWasBilledThere()
    {
        // 14:00 and 19:00 on 1 Nov, both net imports of 2 kWh at day-rate hours. The house really paid 7.6p for the first (a dispatch, billed at the night
        // rate whenever it happens) and 35.6p for the second. The tariff's own rates: 7.9p night, 37.2p day.
        RateSeries import = new([Rate(7.9, "2026-11-01T00:00:00Z", "2026-11-01T05:00:00Z"), Rate(37.2, "2026-11-01T05:00:00Z", "2026-11-01T23:30:00Z"), Rate(7.9, "2026-11-01T23:30:00Z", "2026-11-02T05:00:00Z"), Rate(37.2, "2026-11-02T05:00:00Z")]);
        List<HistoryHour> hours = [Hour(new DateOnly(2026, 11, 1), 14, grid: 2, house: 2, importCost: 15.2), Hour(new DateOnly(2026, 11, 1), 19, grid: 2, house: 2, importCost: 71.2)];
        MonthInputs month = TariffMonth.Build("2026-11", London, hours);
        PricedTariff tariff = Tariff(import);

        double[] plain = TariffPricing.ImportRates(month.Slots, tariff, DispatchBilling.None, month.StartUtc, month.EndUtc);
        double[] observed = TariffPricing.ImportRates(month.Slots, tariff, DispatchBilling.Observed, month.StartUtc, month.EndUtc);

        plain.ShouldAllBe(r => r == 37.2);
        observed[0].ShouldBe(7.9, 0.001); // the 14:00 hour
        observed[2].ShouldBe(35.6, 0.01); // the 19:00 hour paid the day rate: what it really cost per kWh, not the night rate
    }

    // ----- The replay -----

    [TestMethod]
    public void ReplayingAHandCheckedDay_ChargesInTheCheapHours_AndCoversTheDearOnesFromTheBattery()
    {
        // Eight hours, 00:00-08:00 on 1 Nov, no solar, the house using 1 kWh an hour. Power costs 10p to 04:00 and 30p after. A 4 kWh battery with
        // no losses starts empty. The best plan fills it in the cheap hours (4 kWh bought at 10p on top of the 4 kWh the house uses then) and
        // runs the house from it in the dear ones: 8 kWh at 10p = 80p, where doing nothing costs 4 x 10p + 4 x 30p = 160p. One plan for the whole day
        // (ReplanEvery 96): a later plan that sees only the dear hours meets the planner's 1.1x use margin with nothing cheaper to compare, and buys charge
        // at 30p to cover a shortfall that is not there. That edge effect belongs to the end of a month and is listed with the planned figures.
        List<HistoryHour> hours = [.. Enumerable.Range(0, 8).Select(h => Hour(new DateOnly(2026, 11, 1), h, grid: 1, house: 1))];
        MonthInputs month = TariffMonth.Build("2026-11", London, hours);
        RateSeries import = new([Rate(10, "2026-01-01T00:00:00Z", "2026-11-01T04:00:00Z"), Rate(30, "2026-11-01T04:00:00Z", "2026-11-02T00:00:00Z"), Rate(10, "2026-11-02T00:00:00Z")]);
        PricedTariff tariff = new(new TariffRates("E-1R-TEST-F", import, new RateSeries([Rate(0, "2026-01-01T00:00:00Z")])),
            new TariffRates("E-1R-OUT-F", new RateSeries([Rate(5, "2026-01-01T00:00:00Z")]), new RateSeries([Rate(0, "2026-01-01T00:00:00Z")])));
        AutoBattery battery = new(4, 0, 8, 8, 3.68, ChargeEfficiency: 1, DischargeEfficiency: 1);

        double[] rates = TariffPricing.ImportRates(month.Slots, tariff, DispatchBilling.None, month.StartUtc, month.EndUtc);
        RepriceResult doNothing = TariffPricing.Reprice(month, tariff, DispatchBilling.None, London);
        RepriceResult planned = TariffReplay.Run(month, tariff, new ReplaySettings(battery, 0, London, ReplanEvery: 96), rates);

        doNothing.Cost.ImportPence.ShouldBe(160, 0.001);
        planned.Cost.ImportKwh.ShouldBe(8, 0.01);
        planned.Cost.ImportPence.ShouldBe(80, 0.5);
        planned.Cost.ExportKwh.ShouldBe(0, 0.001);
        planned.Cost.EndChargePercent.ShouldBe(0, 0.5);
        planned.Cost.ChargeAdjustmentPence.ShouldBe(0, 0.5);
        planned.Cost.TotalPence.ShouldBe(80, 0.5);
        planned.DailyPence[new DateOnly(2026, 11, 1)].ShouldBe(80, 0.5);
    }

    [TestMethod]
    public void TheCarChargesInTheCheapestHalfHours_UpToTheChargersPower_AndNoEnergyIsLost()
    {
        // Eight half hours from 00:00 on 1 Nov; the car took 6 kWh in the first (dear) one. At 7 kW a half hour holds 3.5 kWh, so on a tariff that
        // is cheap in slots 2-4 the 6 kWh goes into the first two of them (equal prices: the earliest first), 3.5 and 2.5.
        List<MonthSlot> slots = [.. Enumerable.Range(0, 8).Select(i => new MonthSlot(Utc("2026-11-01T00:00:00Z").AddMinutes(30 * i), new DateOnly(2026, 11, 1), 0, 0, 0, i == 0 ? 6 : 0, 0, 0))];
        double[] rates = [30, 30, 10, 10, 10, 30, 30, 30];

        double[] placed = TariffReplay.PlaceCar(slots, rates, London, 7);

        placed.ShouldBe([0, 0, 3.5, 2.5, 0, 0, 0, 0]);
        placed.Sum().ShouldBe(6, 0.0001);
    }

    [TestMethod]
    public void OneNightsCar_StaysInItsOwnNoonToNoonWindow()
    {
        // 19:00-00:00 on the 1st and 00:00-02:00 on the 2nd are one night's charge (window 12:00-12:00); the next evening is another.
        List<MonthSlot> slots = [];
        for (DateTimeOffset t = Utc("2026-11-01T12:00:00Z"); t < Utc("2026-11-03T12:00:00Z"); t = t.AddMinutes(30))
        {
            double car = t == Utc("2026-11-01T19:00:00Z") ? 7 : t == Utc("2026-11-02T20:00:00Z") ? 7 : 0;
            slots.Add(new MonthSlot(t, DateOnly.FromDateTime(t.UtcDateTime), 0, 0, 0, car, 0, 0));
        }

        double[] rates = [.. slots.Select(s => s.Start.Hour is >= 1 and < 5 ? 8.0 : 30.0)];
        double[] placed = TariffReplay.PlaceCar(slots, rates, London, 7);

        // Each night's 7 kWh is two 3.5 kWh half hours at 01:00 of its own window: the first on the 2nd, the second on the 3rd.
        slots.Where((s, i) => placed[i] > 0).Select(s => s.Start).ShouldBe([Utc("2026-11-02T01:00:00Z"), Utc("2026-11-02T01:30:00Z"), Utc("2026-11-03T01:00:00Z"), Utc("2026-11-03T01:30:00Z")]);
        placed.Sum().ShouldBe(14, 0.0001);
    }
}
