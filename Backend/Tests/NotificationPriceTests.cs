using HomeAssistant.Services.Notifications;
using HomeAssistant.Shared.Notifications;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// "A notification if we don't have import or export prices, so they are zero, or null, or NaN" (owner, 2026-12-02), and its
/// counterpart: Octopus Agile really does go to zero and below, which must never be taken for a missing price.
/// </summary>
[TestClass]
public sealed class NotificationPriceTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static DateTimeOffset Local(int month, int day, int hour, int minute = 0) => NotificationDeciderTests.Local(month, day, hour, minute);

    private static readonly NotificationSettings NoQuiet = NotificationSettings.Defaults with { QuietHoursEnabled = false };

    /// <summary>The owner's Intelligent Octopus Go: 7.6p from 23:30 to 05:30, 35.6p otherwise, 12p export.</summary>
    private static List<PriceSlot> IntelligentGo(double night = 7.6, double day = 35.6, double export = 12) =>
        [new(0, night, export), new(330, day, export), new(1410, night, export)];

    /// <summary>Half-hour slots from midnight, price by the half-hour index.</summary>
    private static List<PriceSlot> HalfHours(Func<int, double> import, Func<int, double> export = null!) =>
        [.. Enumerable.Range(0, 48).Select(i => new PriceSlot(i * 30, import(i), export == null ? 12 : export(i)))];

    private static List<PriceProblem> Assess(IReadOnlyList<PriceSlot> today, IReadOnlyList<PriceSlot> tomorrow, int hour, int minute = 0) =>
        PriceHealth.Assess(new PriceFacts(today, tomorrow), hour * 60 + minute, PriceHealth.IsTomorrowDue(hour));

    // ---- Good prices ----

    [TestMethod]
    public void AFixedTariff_IsFine_ForTodayAndTomorrow()
    {
        Assess(IntelligentGo(), IntelligentGo(), 18).ShouldBeEmpty();
        Assess(IntelligentGo(), [], 10).ShouldBeEmpty(); // tomorrow is not due yet
    }

    [TestMethod]
    public void AgilePrices_WithAnIsolatedZero_AndAnIsolatedNegative_AreGenuine()
    {
        List<PriceSlot> agile = HalfHours(i => i switch { 20 => 0, 21 => -4.2, _ => 18 + i % 7 });

        Assess(agile, agile, 12).ShouldBeEmpty();
    }

    [TestMethod]
    public void AWindyNightOfNegativePrices_IsGenuine_EvenForHours()
    {
        // Six hours of -3p: a real plunge, never to be taken for a missing price.
        List<PriceSlot> plunge = HalfHours(i => i is >= 2 and < 14 ? -3.1 : 22);

        Assess(plunge, plunge, 0, 30).ShouldBeEmpty();
    }

    [TestMethod]
    public void OneZeroSlot_OrAnHourAndAHalfOfExactZero_IsNotAProblem()
    {
        List<PriceSlot> ninetyMinutes = HalfHours(i => i is >= 10 and < 13 ? 0 : 20);

        Assess(ninetyMinutes, ninetyMinutes, 9).ShouldBeEmpty();
    }

    // ---- Missing ----

    [TestMethod]
    public void NoSlotsToday_IsMissing_AndNoSlotsTomorrow_IsMissingOnlyOnceItIsDue()
    {
        Assess([], [], 10).Single().Description.ShouldBe("There are no import or export prices for today");

        List<PriceProblem> evening = Assess(IntelligentGo(), [], 17);
        evening.Single().Description.ShouldBe("There are no import or export prices for tomorrow yet");
        evening[0].Import.ShouldBeTrue();
        Assess(IntelligentGo(), [], 16, 59).ShouldBeEmpty();
    }

    [TestMethod]
    public void NothingCoveringNow_OrTomorrowStartingLate_IsMissing()
    {
        List<PriceSlot> starts16 = [new(960, 20, 12)];

        Assess(starts16, IntelligentGo(), 10).Single().Description.ShouldContain("There is no price for now");
        Assess(IntelligentGo(), starts16, 18).Single().Description.ShouldBe("Tomorrow's prices only start at 16:00");
        Assess(starts16, IntelligentGo(), 17).ShouldBeEmpty(); // the 16:00 price is in force at 17:00
    }

    // ---- Not a number, impossible ----

    [TestMethod]
    public void NaN_Infinity_AndImpossibleValues_AreProblems_OnTheRightSide()
    {
        PriceProblem nan = Assess(IntelligentGo(night: double.NaN), IntelligentGo(), 10).Single();
        nan.Description.ShouldBe("The import prices for today include one that is not a number");
        nan.Import.ShouldBeTrue();
        nan.Export.ShouldBeFalse();

        PriceProblem infinite = Assess(IntelligentGo(), IntelligentGo(export: double.PositiveInfinity), 18).Single();
        infinite.Description.ShouldBe("The export prices for tomorrow include one that is not a number");
        infinite.Export.ShouldBeTrue();
        infinite.Import.ShouldBeFalse();

        Assess(IntelligentGo(day: 560), IntelligentGo(), 10).Single().Description.ShouldBe("The import prices for today include an impossible one");
        Assess(IntelligentGo(night: -150), IntelligentGo(), 10).Single().Description.ShouldBe("The import prices for today include an impossible one");
        Assess(IntelligentGo(export: 900), IntelligentGo(), 10).Single().Description.ShouldBe("The export prices for today include an impossible one");
    }

    [TestMethod]
    public void ABadValueThatHasAlreadyPassed_DoesNotCount()
    {
        // The 05:30 slot is NaN but it is 23:40 and the day's last slot is the one in force: only what is left matters.
        List<PriceSlot> today = [new(0, 7.6, 12), new(330, double.NaN, 12), new(1410, 7.6, 12)];

        Assess(today, IntelligentGo(), 23, 40).ShouldBeEmpty();
        Assess(today, IntelligentGo(), 6).Single().Import.ShouldBeTrue();
    }

    // ---- Zero ----

    [TestMethod]
    public void EveryPriceZero_ForTheRestOfTheDay_IsAProblem()
    {
        PriceProblem import = Assess(HalfHours(_ => 0), IntelligentGo(), 10).Single(p => p.Import);
        import.Description.ShouldBe("Every import price for today is zero or less");

        // All negative or zero for a whole day is no tariff either.
        Assess(HalfHours(i => i % 2 == 0 ? 0 : -2), IntelligentGo(), 10).Single().Description.ShouldBe("Every import price for today is zero or less");

        // Export zero all day, import fine.
        PriceProblem export = Assess(HalfHours(_ => 20, _ => 0), IntelligentGo(), 10).Single();
        export.Description.ShouldBe("Every export price for today is zero or less");
        export.Export.ShouldBeTrue();
        export.Import.ShouldBeFalse();
    }

    [TestMethod]
    public void ExactZeroForTwoHoursInARow_IsAProblem()
    {
        List<PriceSlot> prices = HalfHours(i => i is >= 20 and < 24 ? 0 : 25);

        Assess(prices, prices, 9).First(p => p.Day == "today").Description.ShouldBe("The import price for today is exactly zero for 2 hours or more");
    }

    [TestMethod]
    public void WithAnHourOfTheDayLeft_AllZeroProvesNothing()
    {
        // 23:00 with every remaining price zero: only an hour left, so it is not called a lost price.
        Assess(HalfHours(i => i >= 46 ? 0 : 20), IntelligentGo(), 23).ShouldBeEmpty();
    }

    // ---- The notification ----

    private static NotificationInputs Inputs(DateTimeOffset now, PriceFacts prices, NotificationSettings? settings = null,
        IReadOnlyDictionary<string, DateTimeOffset>? starts = null) =>
        new(now, London, settings ?? NoQuiet, [], [], 20, new NotificationFacts(Prices: prices), starts);

    private static IReadOnlyDictionary<string, DateTimeOffset> Starts(DateTimeOffset start) =>
        new Dictionary<string, DateTimeOffset> { [NotificationDecider.EpisodeKey(NotificationTypes.PricesMissing, "prices")] = start };

    private static readonly IReadOnlyDictionary<string, DateTimeOffset> NothingSent = new Dictionary<string, DateTimeOffset>();

    [TestMethod]
    public void MissingPrices_AreToldAboutOnlyAfterFifteenMinutes_InWordsTheOwnerCanUse()
    {
        DateTimeOffset start = Local(12, 2, 17, 5);
        PriceFacts missing = new(IntelligentGo().Select(s => s).ToList(), []);

        NotificationDecider.Decide(Inputs(start.AddMinutes(14), missing, starts: Starts(start)), NothingSent).ShouldBeEmpty();

        List<NotificationCandidate> found = NotificationDecider.Decide(Inputs(start.AddMinutes(15), missing, starts: Starts(start)), NothingSent);
        found.Count.ShouldBe(1);
        found[0].Type.ShouldBe(NotificationTypes.PricesMissing);
        found[0].Title.ShouldBe("Electricity prices are missing");
        found[0].Body.ShouldBe("There are no import or export prices for tomorrow yet. The battery can't plan the cheap window until they are back.");
        found[0].Url.ShouldBe("/battery");
    }

    [TestMethod]
    public void MissingPrices_RepeatEveryTwelveHours_AndSayOnceWhenTheyAreBack()
    {
        DateTimeOffset start = Local(12, 2, 17, 5);
        PriceFacts missing = new([], []);
        string key = $"pricesMissing:ep:prices@{start.UtcDateTime:yyyyMMddHHmm}";
        IReadOnlyDictionary<string, DateTimeOffset> sent = new Dictionary<string, DateTimeOffset> { [key] = start.AddMinutes(15) };

        NotificationDecider.Decide(Inputs(start.AddHours(11), missing, starts: Starts(start)), sent).Where(c => c.Type == NotificationTypes.PricesMissing).ShouldBeEmpty();
        NotificationDecider.Decide(Inputs(start.AddHours(12).AddMinutes(16), missing, starts: Starts(start)), sent)
            .Single(c => c.Type == NotificationTypes.PricesMissing).Key.ShouldBe($"{key}:r1");

        List<NotificationCandidate> back = NotificationDecider.Decide(Inputs(start.AddHours(2), new PriceFacts(IntelligentGo(), IntelligentGo())), sent);
        back.Single().Title.ShouldBe("Prices are back");
        back[0].Key.ShouldBe($"{key}:cleared");
    }

    [TestMethod]
    public void ImportPriceProblems_BreakThroughQuietHours_ButExportOnlyOnesWait()
    {
        DateTimeOffset start = Local(12, 2, 23, 30);
        NotificationSettings quiet = NotificationSettings.Defaults;

        List<NotificationCandidate> importMissing = NotificationDecider.Decide(
            Inputs(start.AddMinutes(20), new PriceFacts(IntelligentGo(), HalfHours(_ => 0)), quiet, Starts(start)), NothingSent);
        importMissing.Single().BypassQuietHours.ShouldBeTrue();

        // Export prices zero all evening: an export problem, so it waits for quiet hours (here 18:00 to 22:00) to end.
        NotificationSettings eveningQuiet = NotificationSettings.Defaults with { QuietStartMinutes = 18 * 60, QuietEndMinutes = 22 * 60 };
        DateTimeOffset exportStart = Local(12, 2, 18, 50);
        PriceFacts exportOnly = new(HalfHours(_ => 20, _ => 0), IntelligentGo());
        NotificationDecider.Decide(Inputs(exportStart.AddMinutes(20), exportOnly, eveningQuiet, Starts(exportStart)), NothingSent).ShouldBeEmpty();
        NotificationDecider.Decide(Inputs(Local(12, 2, 22), exportOnly, eveningQuiet, Starts(exportStart)), NothingSent).Count.ShouldBe(1);
    }

    [TestMethod]
    public void TheListOfProblems_IsShortened_AfterThree()
    {
        DateTimeOffset start = Local(12, 2, 17, 5);
        PriceFacts bad = new(HalfHours(_ => double.NaN, _ => double.NaN), []);

        string body = NotificationDecider.Decide(Inputs(start.AddMinutes(20), bad, starts: Starts(start)), NothingSent).Single().Body;

        body.ShouldContain("The import prices for today include one that is not a number; The export prices for today include one that is not a number; There are no import or export prices for tomorrow yet");
    }

    [TestMethod]
    public void ActiveEpisodeKeys_IncludeThePriceProblem_BeforeItsDebounce()
    {
        NotificationInputs inputs = Inputs(Local(12, 2, 17, 5), new PriceFacts([], []));

        NotificationDecider.ActiveEpisodeKeys(inputs).ShouldContain("pricesMissing|prices");
        NotificationDecider.ActiveEpisodeKeys(Inputs(Local(12, 2, 17, 5), new PriceFacts(IntelligentGo(), IntelligentGo()))).ShouldNotContain("pricesMissing|prices");
    }

    [TestMethod]
    public void PricesMissing_IsAType_OnByDefault()
    {
        NotificationTypes.All.ShouldContain(NotificationTypes.PricesMissing);
        NotificationTypes.DefaultOn(NotificationTypes.PricesMissing).ShouldBeTrue();
        new PushPreferencesDto().Wants(NotificationTypes.PricesMissing).ShouldBeTrue();
    }
}
