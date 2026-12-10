using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared.Energy;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeAssistant.Tests;

/// <summary>
/// The day-ahead prediction kept for each local day (owner, 2026-12-02): which days are due, and which of the
/// projection's hours belong to one. Uses the real Europe/London zone, because the shared FakeTimeProvider is GMT only
/// and so can never show a summer-time or 23/25-hour-day bug.
/// </summary>
[TestClass]
public sealed class ForecastSnapshotTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static readonly IReadOnlySet<DateOnly> NothingDone = new HashSet<DateOnly>();

    private static BatteryProjectionPointDto Hour(DateTimeOffset startUtc, double cost = 1) => new()
    {
        At = startUtc.UtcDateTime.ToString("O"),
        CostPence = cost,
        SolarKwh = 0.5,
        LoadKwh = 0.4,
    };

    private static List<BatteryProjectionPointDto> Hours(DateTimeOffset firstUtc, int count) =>
        [.. Enumerable.Range(0, count).Select(i => Hour(firstUtc.AddHours(i)))];

    // ----- which days are due -----

    [TestMethod]
    public void InTheMorning_OnlyTodayIsDue()
    {
        List<DateOnly> due = ForecastSnapshots.DaysDue(new DateTimeOffset(2026, 12, 2, 7, 0, 0, TimeSpan.Zero), London, NothingDone);

        due.ShouldBe([new DateOnly(2026, 12, 2)]);
    }

    [TestMethod]
    public void FromTenInTheEvening_TomorrowIsDueToo()
    {
        List<DateOnly> due = ForecastSnapshots.DaysDue(new DateTimeOffset(2026, 12, 2, 22, 0, 0, TimeSpan.Zero), London, NothingDone);

        due.ShouldBe([new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 3)]);
    }

    [TestMethod]
    public void BeforeTenInTheEvening_TomorrowIsNotDue()
    {
        List<DateOnly> due = ForecastSnapshots.DaysDue(new DateTimeOffset(2026, 12, 2, 21, 59, 0, TimeSpan.Zero), London, NothingDone);

        due.ShouldNotContain(new DateOnly(2026, 12, 3));
    }

    [TestMethod]
    public void InSummer_TheEveningIsMeasuredOnTheLocalClock()
    {
        // 21:30 UTC on 10 July is 22:30 in London (BST): tomorrow is due. 20:30 UTC is 21:30: it is not.
        ForecastSnapshots.DaysDue(new DateTimeOffset(2026, 7, 10, 21, 30, 0, TimeSpan.Zero), London, NothingDone)
            .ShouldContain(new DateOnly(2026, 7, 11));
        ForecastSnapshots.DaysDue(new DateTimeOffset(2026, 7, 10, 20, 30, 0, TimeSpan.Zero), London, NothingDone)
            .ShouldNotContain(new DateOnly(2026, 7, 11));
    }

    [TestMethod]
    public void JustAfterLocalMidnightInSummer_TodayIsTheNewLocalDay()
    {
        // 23:30 UTC on 10 July is 00:30 on 11 July in London.
        List<DateOnly> due = ForecastSnapshots.DaysDue(new DateTimeOffset(2026, 7, 10, 23, 30, 0, TimeSpan.Zero), London, NothingDone);

        due.ShouldBe([new DateOnly(2026, 7, 11)]);
    }

    [TestMethod]
    public void ADayAlreadyStored_IsNotDueAgain()
    {
        HashSet<DateOnly> done = [new DateOnly(2026, 12, 2)];

        List<DateOnly> due = ForecastSnapshots.DaysDue(new DateTimeOffset(2026, 12, 2, 22, 30, 0, TimeSpan.Zero), London, done);

        due.ShouldBe([new DateOnly(2026, 12, 3)]);
    }

    // ----- which hours belong to a day -----

    [TestMethod]
    public void AWinterDayHoldsItsTwentyFourHours_NothingOfTheNeighbours()
    {
        DateTimeOffset madeAt = new(2026, 12, 2, 22, 5, 0, TimeSpan.Zero);
        List<BatteryProjectionPointDto> points = Hours(new DateTimeOffset(2026, 12, 2, 22, 0, 0, TimeSpan.Zero), 60);

        ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(new DateOnly(2026, 12, 3), points, madeAt, London);

        snapshot.ShouldNotBeNull();
        snapshot.Date.ShouldBe("2026-12-03");
        snapshot.Points.Count.ShouldBe(24);
        snapshot.Points[0].At.ShouldStartWith("2026-12-03T00:00:00");
        snapshot.Points[^1].At.ShouldStartWith("2026-12-03T23:00:00");
        snapshot.MadeAt.ShouldStartWith("2026-12-02T22:05:00");
    }

    [TestMethod]
    public void ASummerDayStartsAnHourBeforeUtcMidnight()
    {
        // 11 July in London (BST) runs from 23:00 UTC on the 10th to 23:00 UTC on the 11th.
        DateTimeOffset madeAt = new(2026, 7, 10, 20, 0, 0, TimeSpan.Zero);
        List<BatteryProjectionPointDto> points = Hours(new DateTimeOffset(2026, 7, 10, 20, 0, 0, TimeSpan.Zero), 60);

        ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(new DateOnly(2026, 7, 11), points, madeAt, London);

        snapshot.ShouldNotBeNull();
        snapshot.Points.Count.ShouldBe(24);
        snapshot.Points[0].At.ShouldStartWith("2026-07-10T23:00:00");
        snapshot.Points[^1].At.ShouldStartWith("2026-07-11T22:00:00");
    }

    [TestMethod]
    public void TheDayTheClocksGoForward_HasTwentyThreeHours()
    {
        // 28 March 2027: 00:00 GMT to 23:00 UTC (BST from 01:00 GMT).
        DateTimeOffset madeAt = new(2027, 3, 27, 22, 0, 0, TimeSpan.Zero);
        List<BatteryProjectionPointDto> points = Hours(madeAt, 60);

        ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(new DateOnly(2027, 3, 28), points, madeAt, London);

        snapshot.ShouldNotBeNull();
        snapshot.Points.Count.ShouldBe(23);
        snapshot.Points[0].At.ShouldStartWith("2027-03-28T00:00:00");
        snapshot.Points[^1].At.ShouldStartWith("2027-03-28T22:00:00");
    }

    [TestMethod]
    public void TheDayTheClocksGoBack_HasTwentyFiveHours()
    {
        // 25 October 2026: 23:00 UTC on the 24th to 00:00 UTC on the 26th.
        DateTimeOffset madeAt = new(2026, 10, 24, 20, 0, 0, TimeSpan.Zero);
        List<BatteryProjectionPointDto> points = Hours(madeAt, 60);

        ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(new DateOnly(2026, 10, 25), points, madeAt, London);

        snapshot.ShouldNotBeNull();
        snapshot.Points.Count.ShouldBe(25);
        snapshot.Points[0].At.ShouldStartWith("2026-10-24T23:00:00");
        snapshot.Points[^1].At.ShouldStartWith("2026-10-25T23:00:00");
    }

    [TestMethod]
    public void TheHourAlreadyPartGoneWhenItWasMade_IsLeftOut()
    {
        // Made at 14:20: its first point is the 14:00 hour, of which only 40 minutes were predicted.
        DateTimeOffset madeAt = new(2026, 12, 2, 14, 20, 0, TimeSpan.Zero);
        List<BatteryProjectionPointDto> points = Hours(new DateTimeOffset(2026, 12, 2, 14, 0, 0, TimeSpan.Zero), 30);

        ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(new DateOnly(2026, 12, 2), points, madeAt, London);

        snapshot.ShouldNotBeNull();
        snapshot.Points.Count.ShouldBe(9);
        snapshot.Points[0].At.ShouldStartWith("2026-12-02T15:00:00");
    }

    [TestMethod]
    public void AProjectionMadeExactlyOnTheHour_KeepsThatHour()
    {
        DateTimeOffset madeAt = new(2026, 12, 2, 14, 0, 0, TimeSpan.Zero);
        List<BatteryProjectionPointDto> points = Hours(madeAt, 30);

        ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(new DateOnly(2026, 12, 2), points, madeAt, London);

        snapshot.ShouldNotBeNull();
        snapshot.Points[0].At.ShouldStartWith("2026-12-02T14:00:00");
    }

    [TestMethod]
    public void ADayWithNothingLeftToPredict_HasNoSnapshot()
    {
        DateTimeOffset madeAt = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        List<BatteryProjectionPointDto> points = Hours(madeAt, 30);

        // Yesterday is over, and a day beyond the projection's reach has no points.
        ForecastSnapshots.Build(new DateOnly(2026, 12, 1), points, madeAt, London).ShouldBeNull();
        ForecastSnapshots.Build(new DateOnly(2026, 12, 20), points, madeAt, London).ShouldBeNull();
    }

    [TestMethod]
    public void APointWithAnUnreadableTime_IsSkipped_AndThePointsKeepTheirValues()
    {
        DateTimeOffset madeAt = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);
        List<BatteryProjectionPointDto> points = Hours(madeAt, 3);
        points.Insert(1, new BatteryProjectionPointDto { At = "not a time" });
        points[0].CostPence = -42.5;

        ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(new DateOnly(2026, 12, 2), points, madeAt, London);

        snapshot.ShouldNotBeNull();
        snapshot.Points.Count.ShouldBe(3);
        snapshot.Points[0].CostPence.ShouldBe(-42.5);
        snapshot.Points[0].SolarKwh.ShouldBe(0.5);
    }

    [TestMethod]
    public void ASnapshot_SurvivesAJsonRoundTrip()
    {
        DateTimeOffset madeAt = new(2026, 12, 2, 22, 5, 0, TimeSpan.Zero);
        ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(new DateOnly(2026, 12, 3),
            Hours(new DateTimeOffset(2026, 12, 2, 22, 0, 0, TimeSpan.Zero), 30), madeAt, London);

        System.Text.Json.JsonSerializerOptions options = new(System.Text.Json.JsonSerializerDefaults.Web);
        string json = System.Text.Json.JsonSerializer.Serialize(snapshot, options);
        ForecastSnapshotDto? back = System.Text.Json.JsonSerializer.Deserialize<ForecastSnapshotDto>(json, options);

        json.ShouldContain("\"madeAt\"");
        json.ShouldContain("\"points\"");
        back!.Date.ShouldBe("2026-12-03");
        back.Points.Count.ShouldBe(snapshot!.Points.Count);
    }

    // ----- the sunlight behind the forecast -----

    /// <summary>A read of Open-Meteo as it really comes: 7 days back and 8 forward from the day it was made, hourly, the value the hour's index.</summary>
    private static SunlightFetch Fetch(DateTimeOffset madeAt)
    {
        DateTime first = DateTime.SpecifyKind(madeAt.UtcDateTime.Date.AddDays(-7), DateTimeKind.Utc);
        Dictionary<DateTime, double> hours = Enumerable.Range(0, 15 * 24).ToDictionary(i => first.AddHours(i), i => (double)i);
        return new SunlightFetch(hours, madeAt.AddMinutes(-20), 53.5, -1.25);
    }

    [TestMethod]
    public void ASnapshot_KeepsTheSunlightFromAWeekBackToTheEndOfItsDay()
    {
        DateTimeOffset madeAt = new(2026, 12, 2, 22, 5, 0, TimeSpan.Zero);

        ForecastSnapshotDto snapshot = ForecastSnapshots.Build(new DateOnly(2026, 12, 3),
            Hours(new DateTimeOffset(2026, 12, 2, 22, 0, 0, TimeSpan.Zero), 30), madeAt, London, Fetch(madeAt))!;

        ForecastSunlightDto sunlight = snapshot.Sunlight!;
        DateTimeOffset.Parse(sunlight.From).ShouldBe(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero));
        sunlight.Wm2.Count.ShouldBe(9 * 24);
        sunlight.Wm2[0].ShouldBe(0);
        sunlight.Wm2[^1].ShouldBe((9 * 24) - 1);
        DateTimeOffset.Parse(sunlight.FetchedAt).ShouldBe(madeAt.AddMinutes(-20));
        sunlight.Latitude.ShouldBe(53.5);
        sunlight.Longitude.ShouldBe(-1.25);
        sunlight.IsValid().ShouldBeTrue();
    }

    [TestMethod]
    public void AnHourOpenMeteoGaveNothingFor_IsAGapNotAShift()
    {
        DateTimeOffset madeAt = new(2026, 12, 2, 22, 5, 0, TimeSpan.Zero);
        SunlightFetch whole = Fetch(madeAt);
        Dictionary<DateTime, double> hours = whole.Hours.ToDictionary(kv => kv.Key, kv => kv.Value);
        hours.Remove(new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));

        ForecastSunlightDto sunlight = ForecastSnapshots.SunlightFor(new DateOnly(2026, 12, 3), whole with { Hours = hours }, madeAt, London)!;

        sunlight.Wm2[1].ShouldBeNull();
        sunlight.Wm2[2].ShouldBe(2);
    }

    [TestMethod]
    public void InSummer_TheSunlightKeptFollowsTheLocalDays()
    {
        DateTimeOffset madeAt = new(2026, 7, 10, 21, 5, 0, TimeSpan.Zero);

        ForecastSunlightDto sunlight = ForecastSnapshots.SunlightFor(new DateOnly(2026, 7, 11), Fetch(madeAt), madeAt, London)!;

        DateTimeOffset.Parse(sunlight.From).ShouldBe(new DateTimeOffset(2026, 7, 3, 0, 0, 0, TimeSpan.Zero));
        sunlight.Wm2[^1].ShouldNotBeNull();
        DateTimeOffset.Parse(sunlight.From).AddHours(sunlight.Wm2.Count).ShouldBe(new DateTimeOffset(2026, 7, 11, 23, 0, 0, TimeSpan.Zero));
    }

    [TestMethod]
    public void WithoutAReadOfOpenMeteo_TheSnapshotHasNoSunlight()
    {
        DateTimeOffset madeAt = new(2026, 12, 2, 22, 5, 0, TimeSpan.Zero);

        ForecastSnapshotDto snapshot = ForecastSnapshots.Build(new DateOnly(2026, 12, 3),
            Hours(new DateTimeOffset(2026, 12, 2, 22, 0, 0, TimeSpan.Zero), 30), madeAt, London)!;

        snapshot.Sunlight.ShouldBeNull();
    }

    [TestMethod]
    public void WhatGoesToABrowser_HasNoLocation()
    {
        ForecastSunlightDto stored = ForecastSnapshots.SunlightFor(new DateOnly(2026, 12, 3),
            Fetch(new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero)), new DateTimeOffset(2026, 12, 2, 22, 5, 0, TimeSpan.Zero), London)!;

        ForecastSunlightDto sent = stored.WithoutLocation();

        sent.Latitude.ShouldBeNull();
        sent.Longitude.ShouldBeNull();
        sent.Wm2.ShouldBe(stored.Wm2);
        sent.From.ShouldBe(stored.From);
        sent.FetchedAt.ShouldBe(stored.FetchedAt);
    }

    [TestMethod]
    public void NonsenseSunlight_IsNotValid()
    {
        ForecastSunlightDto good = new() { FetchedAt = "2026-12-02T22:00:00Z", From = "2026-11-25T00:00:00Z", Wm2 = [1, null, 3], Latitude = 53, Longitude = -1 };

        good.IsValid().ShouldBeTrue();
        new ForecastSunlightDto { FetchedAt = good.FetchedAt, From = good.From, Wm2 = [] }.IsValid().ShouldBeFalse();
        new ForecastSunlightDto { FetchedAt = good.FetchedAt, From = "x", Wm2 = [1] }.IsValid().ShouldBeFalse();
        new ForecastSunlightDto { FetchedAt = good.FetchedAt, From = good.From, Wm2 = [1], Latitude = 100 }.IsValid().ShouldBeFalse();
        new ForecastSunlightDto { FetchedAt = good.FetchedAt, From = good.From, Wm2 = [.. new double?[ForecastSunlightDto.MaximumHours + 1]] }.IsValid().ShouldBeFalse();
    }
}
