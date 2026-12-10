using HomeAssistant.Shared.Energy;
using System.Globalization;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>
/// Names the place whose weather the planner forecast solar from, so that a wrong home location is obvious on the battery
/// page (owner, 2026-12-10). The name comes from a list of town centres built into the app: the house's location is sent
/// nowhere for it. Only the name leaves the app, or, with no listed town nearby, the location to the nearest 0.1°. Never log
/// or publish anything finer: anyone with the house ID can read the page.
/// </summary>
internal static partial class PlaceNames
{
    /// <summary>The furthest a town can be and still name the house.</summary>
    public const double MaximumKm = 30;

    /// <summary>What to publish about the weather behind a projection; <paramref name="fetch"/> is null when none was used.</summary>
    public static WeatherPlaceDto Describe(SunlightFetch? fetch)
    {
        if (fetch == null)
        {
            return new WeatherPlaceDto { Used = false };
        }

        string? place = Nearest(fetch.Latitude, fetch.Longitude);
        return new WeatherPlaceDto
        {
            Used = true,
            Place = place,
            Area = place == null ? Area(fetch.Latitude, fetch.Longitude) : null
        };
    }

    /// <summary>The nearest listed town within <see cref="MaximumKm"/>, or null.</summary>
    public static string? Nearest(double latitude, double longitude)
    {
        string? name = null;
        double best = MaximumKm;
        foreach ((string Name, double Latitude, double Longitude) place in Places)
        {
            double km = Kilometres(latitude, longitude, place.Latitude, place.Longitude);
            if (km <= best)
            {
                name = place.Name;
                best = km;
            }
        }

        return name;
    }

    /// <summary>"52.4° N, 4.9° E": to the nearest 0.1° (about 10 km) and no finer.</summary>
    private static string Area(double latitude, double longitude)
    {
        double north = Math.Round(latitude, 1, MidpointRounding.AwayFromZero);
        double east = Math.Round(longitude, 1, MidpointRounding.AwayFromZero);
        return string.Create(CultureInfo.InvariantCulture,
            $"{Math.Abs(north):F1}° {(north < 0 ? 'S' : 'N')}, {Math.Abs(east):F1}° {(east < 0 ? 'W' : 'E')}");
    }

    private static double Kilometres(double fromLatitude, double fromLongitude, double toLatitude, double toLongitude)
    {
        const double earthKm = 6371;
        double radians = Math.PI / 180;
        double dLatitude = (toLatitude - fromLatitude) * radians;
        double dLongitude = (toLongitude - fromLongitude) * radians;
        double a = Math.Pow(Math.Sin(dLatitude / 2), 2)
            + Math.Cos(fromLatitude * radians) * Math.Cos(toLatitude * radians) * Math.Pow(Math.Sin(dLongitude / 2), 2);
        return 2 * earthKm * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }
}
