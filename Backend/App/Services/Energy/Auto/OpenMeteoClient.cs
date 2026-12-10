using HomeAssistant.Weather.WeatherApi;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>One successful read of Open-Meteo: the figures, when they were read and the location asked about.</summary>
public record SunlightFetch(IReadOnlyDictionary<DateTime, double> Hours, DateTimeOffset FetchedAt, double Latitude, double Longitude);

public interface ISunlightForecast
{
    /// <summary>The read behind what <see cref="GetAsync"/> last returned, kept with each day's forecast; null before the first one.</summary>
    SunlightFetch? LastFetch { get; }

    /// <summary>
    /// Sunlight (shortwave radiation, W/m²) by UTC hour start, for the last 7 days (observed) and today plus the next 7 (forecast),
    /// or null when the house's location is unknown or Open-Meteo can't be reached and nothing is cached.
    /// </summary>
    Task<IReadOnlyDictionary<DateTime, double>?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Open-Meteo's free forecast API (owner's choice, 2026-12-01), fetched by each house's own app for its own location
/// (HA <c>zone.home</c>): with no location, there is no weather adjustment and the solar forecast is last week's
/// average. Refreshed every hour, a few minutes past it when Open-Meteo has published its update, and sooner after a
/// failure, so the Auto plan re-plans on the latest forecast through the day.
/// </summary>
internal class OpenMeteoClient : ISunlightForecast
{
    private const string Url = "https://api.open-meteo.com/v1/forecast";

    private readonly HttpClient _httpClient;
    private readonly LocationProvider _location;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OpenMeteoClient> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private IReadOnlyDictionary<DateTime, double>? _cached;
    private DateTimeOffset _refreshAfter = DateTimeOffset.MinValue;
    private bool _warnedNoLocation;

    public SunlightFetch? LastFetch { get; private set; }

    public OpenMeteoClient(HttpClient httpClient, LocationProvider location, TimeProvider timeProvider, ILogger<OpenMeteoClient> logger)
    {
        _httpClient = httpClient;
        _location = location;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<IReadOnlyDictionary<DateTime, double>?> GetAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (now < _refreshAfter)
        {
            return _cached;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (now < _refreshAfter)
            {
                return _cached;
            }

            LocationProvider.Location? location = await _location.GetLocationAsync();
            if (location == null || (Math.Abs(location.Latitude) < 0.001 && Math.Abs(location.Longitude) < 0.001))
            {
                if (!_warnedNoLocation)
                {
                    _logger.LogWarning("The house's location (zone.home) is not set: the Auto plan forecasts solar from last week alone, without the weather");
                    _warnedNoLocation = true;
                }

                _refreshAfter = now.AddMinutes(10);
                return _cached;
            }

            string url = string.Create(CultureInfo.InvariantCulture,
                $"{Url}?latitude={location.Latitude:F2}&longitude={location.Longitude:F2}&hourly=shortwave_radiation&past_days=7&forecast_days=8&timezone=UTC");
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using HttpResponseMessage response = await _httpClient.GetAsync(url, timeout.Token);
            response.EnsureSuccessStatusCode();
            _cached = Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            // Rounded as they were written into the request.
            LastFetch = new SunlightFetch(_cached, now, Math.Round(location.Latitude, 2), Math.Round(location.Longitude, 2));

            // Open-Meteo updates hourly; fetch again five minutes past the next hour.
            DateTimeOffset hourStart = new(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
            _refreshAfter = hourStart.AddHours(1).AddMinutes(5);
            return _cached;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _logger.LogWarning("Could not read the sunlight forecast from Open-Meteo ({Message}); using the last one, if any", ex.Message);
            _refreshAfter = now.AddMinutes(10);
            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static Dictionary<DateTime, double> Parse(string json)
    {
        Dictionary<DateTime, double> result = [];
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement hourly = document.RootElement.GetProperty("hourly");
        JsonElement times = hourly.GetProperty("time");
        JsonElement values = hourly.GetProperty("shortwave_radiation");
        for (int i = 0; i < times.GetArrayLength() && i < values.GetArrayLength(); i++)
        {
            if (values[i].ValueKind == JsonValueKind.Number
                && DateTime.TryParse(times[i].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime at))
            {
                result[DateTime.SpecifyKind(at, DateTimeKind.Utc)] = values[i].GetDouble();
            }
        }

        return result;
    }
}
