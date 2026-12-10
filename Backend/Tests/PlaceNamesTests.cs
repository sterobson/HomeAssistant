using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Shared.Energy;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace HomeAssistant.Tests;

/// <summary>
/// Naming the place the weather forecast was for (owner, 2026-12-10). Every location here is a public town centre or open
/// country, never a house.
/// </summary>
[TestClass]
public sealed class PlaceNamesTests
{
    private static WeatherPlaceDto Describe(double latitude, double longitude) =>
        PlaceNames.Describe(new SunlightFetch(new Dictionary<DateTime, double>(), DateTimeOffset.UnixEpoch, latitude, longitude));

    [TestMethod]
    public void HomeAssistantsDefaultLocation_IsNamedAmsterdam()
    {
        WeatherPlaceDto weather = Describe(52.37, 4.89);

        weather.Used.ShouldBeTrue();
        weather.Place.ShouldBe("Amsterdam");
        weather.Area.ShouldBeNull();
    }

    [TestMethod]
    public void AHouseJustOutsideATown_TakesItsName()
    {
        // A few kilometres west of York's centre.
        PlaceNames.Nearest(53.96, -1.18).ShouldBe("York");
    }

    [TestMethod]
    public void TheNearestOfTwoTowns_Wins()
    {
        PlaceNames.Nearest(53.99, -1.52).ShouldBe("Harrogate");
        PlaceNames.Nearest(53.79, -1.08).ShouldBe("Selby");
    }

    [TestMethod]
    public void FarFromEveryListedPlace_OnlyTheNearestTenthOfADegreeIsGiven()
    {
        // Mid Atlantic.
        WeatherPlaceDto weather = Describe(45.04, -30.07);

        weather.Used.ShouldBeTrue();
        weather.Place.ShouldBeNull();
        weather.Area.ShouldBe("45.0° N, 30.1° W");
    }

    [TestMethod]
    public void SouthAndEast_AreSaidSo() => Describe(-40.26, 90.04).Area.ShouldBe("40.3° S, 90.0° E");

    [TestMethod]
    public void WithNoForecast_NothingIsNamed()
    {
        WeatherPlaceDto weather = PlaceNames.Describe(null);

        weather.Used.ShouldBeFalse();
        weather.Place.ShouldBeNull();
        weather.Area.ShouldBeNull();
    }

    [TestMethod]
    public void BothBangors_AreKnown()
    {
        PlaceNames.Nearest(53.23, -4.13).ShouldBe("Bangor");
        PlaceNames.Nearest(54.66, -5.67).ShouldBe("Bangor");
    }

    /// <summary>The page tells "no forecast" from "not reported" by <c>used: false</c>, so no serialiser may drop it.</summary>
    [TestMethod]
    public void NoForecast_IsStillSaidOnTheWire()
    {
        // The options the app posts the plan with; the Functions app's are camel case too and, like these, drop nothing.
        JsonSerializerOptions options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        string json = JsonSerializer.Serialize(new BatteryPlanDto { Weather = PlaceNames.Describe(null) }, options);

        json.ShouldContain("\"weather\":{\"used\":false,\"place\":null,\"area\":null}");
    }
}
