using HomeAssistant.apps.Energy.Octopus;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Tariffs;

/// <summary>A tariff's published unit rates and standing charges for a window, ready to price with.</summary>
/// <param name="TariffCode">E.g. E-1R-GO-VAR-22-10-14-F.</param>
public sealed record TariffRates(string TariffCode, RateSeries Unit, RateSeries Standing);

/// <summary>Rates, or why there are none ("Not offered in region F", "Octopus is not answering").</summary>
public sealed record TariffRatesResult(TariffRates? Rates, string? Error);

public interface IOctopusTariffSource
{
    /// <summary>The public product list as of <paramref name="availableAt"/>, or null when Octopus cannot be reached.</summary>
    Task<IReadOnlyList<OctopusProduct>?> GetProductsAsync(DateTimeOffset availableAt, CancellationToken cancellationToken);

    /// <summary>The direct debit rates of a product in a region over [<paramref name="from"/>, <paramref name="to"/>).</summary>
    Task<TariffRatesResult> GetRatesAsync(string productCode, string region, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

/// <summary>
/// Octopus's public product and rate endpoints (no key: the owner's account API is never touched). Shapes read from the live API
/// on 2026-12-02: <c>/v1/products/</c> lists products, <c>/v1/products/{code}/</c> names each region's tariff code under one of
/// <c>single_register_electricity_tariffs</c> or <c>four_rate_ev_electricity_tariffs</c> (keyed <c>_A</c>..<c>_P</c>, then by
/// payment method: <c>direct_debit_monthly</c>, or <c>varying</c> for Flexible), and the unit rates and standing charges follow.
/// Intelligent Go publishes only a day and a night rate (<see cref="FourRateTariff"/> places the night window); every other
/// product's <c>standard-unit-rates</c> carry their own time periods. Octopus's API often answers 410 for a request that works a
/// moment later, so 410, 429 and 5xx are retried.
///
/// A month that is over never changes, so its answers are kept in the app's cache folder (<c>tariff-rates</c>) and read from
/// there next time; a month still running is always asked for fresh.
/// </summary>
public sealed class OctopusTariffClient : IOctopusTariffSource
{
    private const string BaseUrl = "https://api.octopus.energy/v1/";
    private const int Attempts = 4;
    private const string FourRateGroup = "four_rate_ev_electricity_tariffs";

    private static readonly string[] TariffGroups = ["single_register_electricity_tariffs", FourRateGroup];

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _httpClient;
    private readonly ILogger<OctopusTariffClient> _logger;
    private readonly string? _cacheFolder;
    private readonly TimeProvider _timeProvider;
    private readonly TimeZoneInfo _zone;
    private readonly TimeSpan _retryDelay;

    public OctopusTariffClient(HttpClient httpClient, ILogger<OctopusTariffClient> logger, string? cacheFolder, TimeProvider timeProvider)
        : this(httpClient, logger, cacheFolder, timeProvider, timeProvider.LocalTimeZone, TimeSpan.FromMilliseconds(700))
    {
    }

    internal OctopusTariffClient(HttpClient httpClient, ILogger<OctopusTariffClient> logger, string? cacheFolder, TimeProvider timeProvider,
        TimeZoneInfo zone, TimeSpan retryDelay)
    {
        _httpClient = httpClient;
        _logger = logger;
        _cacheFolder = string.IsNullOrEmpty(cacheFolder) ? null : Path.Combine(cacheFolder, "tariff-rates");
        _timeProvider = timeProvider;
        _zone = zone;
        _retryDelay = retryDelay;
    }

    public async Task<IReadOnlyList<OctopusProduct>?> GetProductsAsync(DateTimeOffset availableAt, CancellationToken cancellationToken)
    {
        string at = availableAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        string cacheName = $"products_{availableAt.UtcDateTime:yyyyMMdd}.json";
        bool closed = availableAt < _timeProvider.GetUtcNow().AddDays(-1);
        if (closed && ReadCache<List<OctopusProduct>>(cacheName) is { Count: > 0 } cached)
        {
            return cached;
        }

        List<OctopusProduct> all = [];
        string? url = $"{BaseUrl}products/?is_business=false&available_at={at}";
        while (url != null)
        {
            OctopusProductList? page = await GetJsonAsync<OctopusProductList>(url, cancellationToken);
            if (page == null)
            {
                return null;
            }

            all.AddRange(page.Results);
            url = page.Next;
        }

        if (closed && all.Count > 0)
        {
            WriteCache(cacheName, all);
        }

        return all;
    }

    public async Task<TariffRatesResult> GetRatesAsync(string productCode, string region, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        string cacheName = $"{productCode}_{region}_{from.UtcDateTime:yyyyMMddHH}_{to.UtcDateTime:yyyyMMddHH}.json";
        bool closed = to < _timeProvider.GetUtcNow().AddDays(-1);
        if (closed && ReadCache<CachedRates>(cacheName) is { } hit && !string.IsNullOrEmpty(hit.TariffCode))
        {
            return new TariffRatesResult(new TariffRates(hit.TariffCode, new RateSeries(hit.Unit), new RateSeries(hit.Standing)), null);
        }

        JsonElement? product = await GetJsonAsync<JsonElement?>($"{BaseUrl}products/{Uri.EscapeDataString(productCode)}/", cancellationToken);
        if (product is not { ValueKind: JsonValueKind.Object } detail)
        {
            return new TariffRatesResult(null, "Octopus's product page could not be read");
        }

        (string? tariffCode, bool fourRate) = FindTariffCode(detail, region);
        if (tariffCode == null)
        {
            return new TariffRatesResult(null, $"Not offered in region {region}");
        }

        string baseUrl = $"{BaseUrl}products/{Uri.EscapeDataString(productCode)}/electricity-tariffs/{Uri.EscapeDataString(tariffCode)}/";
        string window = $"period_from={from.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}&period_to={to.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss'Z'}&page_size=1500";

        List<OctopusTariffRate>? standard = await GetAllRatesAsync($"{baseUrl}standard-unit-rates/?{window}", cancellationToken);
        if (standard == null)
        {
            return new TariffRatesResult(null, "Octopus's rates could not be read");
        }

        List<OctopusTariffRate> unit = standard;
        if (unit.Count == 0 && fourRate)
        {
            List<OctopusTariffRate>? day = await GetAllRatesAsync($"{baseUrl}day-unit-rates/?{window}", cancellationToken);
            List<OctopusTariffRate>? night = await GetAllRatesAsync($"{baseUrl}night-unit-rates/?{window}", cancellationToken);
            if (day == null || night == null)
            {
                return new TariffRatesResult(null, "Octopus's rates could not be read");
            }

            unit = day.Count > 0 && night.Count > 0 ? FourRateTariff.Synthesise(day, night, from.UtcDateTime, to.UtcDateTime, _zone) : [];
        }

        List<OctopusTariffRate>? standing = await GetAllRatesAsync($"{baseUrl}standing-charges/?{window}", cancellationToken);
        if (standing == null)
        {
            return new TariffRatesResult(null, "Octopus's standing charges could not be read");
        }

        if (closed && unit.Count > 0 && standing.Count > 0)
        {
            WriteCache(cacheName, new CachedRates { TariffCode = tariffCode, Unit = unit, Standing = standing });
        }

        return new TariffRatesResult(new TariffRates(tariffCode, new RateSeries(unit), new RateSeries(standing)), null);
    }

    /// <summary>The region's tariff code in a product's detail, taking direct debit when offered and the only payment method otherwise.</summary>
    internal static (string? Code, bool FourRate) FindTariffCode(JsonElement detail, string region)
    {
        foreach (string group in TariffGroups)
        {
            if (!detail.TryGetProperty(group, out JsonElement regions) || regions.ValueKind != JsonValueKind.Object
                || !regions.TryGetProperty("_" + region, out JsonElement methods) || methods.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            JsonElement chosen = methods.TryGetProperty("direct_debit_monthly", out JsonElement dd) ? dd : methods.EnumerateObject().Select(p => p.Value).FirstOrDefault();
            if (chosen.ValueKind == JsonValueKind.Object && chosen.TryGetProperty("code", out JsonElement code) && code.GetString() is { Length: > 0 } text)
            {
                return (text, group == FourRateGroup);
            }
        }

        return (null, false);
    }

    private async Task<List<OctopusTariffRate>?> GetAllRatesAsync(string firstUrl, CancellationToken cancellationToken)
    {
        List<OctopusTariffRate> all = [];
        string? url = firstUrl;
        while (url != null)
        {
            // 404 is an endpoint the product does not have (day-unit-rates on an ordinary tariff): no rates, not a failure.
            HttpStatusCode status = HttpStatusCode.OK;
            RatePage? page = await GetJsonAsync<RatePage>(url, cancellationToken, code => status = code);
            if (page == null)
            {
                return status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest ? [] : null;
            }

            all.AddRange(page.Results.Select(r => new OctopusTariffRate
            {
                ValueIncVat = r.ValueIncVat,
                ValueExcVat = r.ValueExcVat,
                // A record with no start applies from the beginning of time.
                ValidFrom = r.ValidFrom ?? new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ValidTo = r.ValidTo,
                PaymentMethod = r.PaymentMethod,
            }));
            url = page.Next;
        }

        return all;
    }

    /// <summary>A page of rates as Octopus sends them, tolerating a missing <c>valid_from</c> (seen on Agile's answers).</summary>
    private sealed class RatePage
    {
        [JsonPropertyName("next")]
        public string? Next { get; set; }

        [JsonPropertyName("results")]
        public List<RateRecord> Results { get; set; } = [];
    }

    private sealed class RateRecord
    {
        [JsonPropertyName("value_exc_vat")]
        public decimal ValueExcVat { get; set; }

        [JsonPropertyName("value_inc_vat")]
        public decimal ValueIncVat { get; set; }

        [JsonPropertyName("valid_from")]
        public DateTime? ValidFrom { get; set; }

        [JsonPropertyName("valid_to")]
        public DateTime? ValidTo { get; set; }

        [JsonPropertyName("payment_method")]
        public string? PaymentMethod { get; set; }
    }

    private async Task<T?> GetJsonAsync<T>(string url, CancellationToken cancellationToken, Action<HttpStatusCode>? onStatus = null)
    {
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                using HttpResponseMessage response = await _httpClient.GetAsync(url, cancellationToken);
                onStatus?.Invoke(response.StatusCode);
                if (response.IsSuccessStatusCode)
                {
                    return JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(cancellationToken), ReadOptions);
                }

                bool transient = response.StatusCode is HttpStatusCode.Gone or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                if (!transient)
                {
                    _logger.LogInformation("Octopus answered {Status} for {Url}", (int)response.StatusCode, url);
                    return default;
                }

                _logger.LogDebug("Octopus answered {Status} for {Url} (attempt {Attempt})", (int)response.StatusCode, url, attempt);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Could not reach Octopus for {Url} (attempt {Attempt})", url, attempt);
            }

            if (attempt < Attempts)
            {
                await Task.Delay(_retryDelay * attempt, cancellationToken);
            }
        }

        _logger.LogWarning("Octopus did not answer {Url} after {Attempts} attempts", url, Attempts);
        return default;
    }

    private sealed class CachedRates
    {
        [JsonPropertyName("tariffCode")]
        public string TariffCode { get; set; } = string.Empty;

        [JsonPropertyName("unit")]
        public List<OctopusTariffRate> Unit { get; set; } = [];

        [JsonPropertyName("standing")]
        public List<OctopusTariffRate> Standing { get; set; } = [];
    }

    private T? ReadCache<T>(string name)
    {
        if (_cacheFolder == null)
        {
            return default;
        }

        try
        {
            string path = Path.Combine(_cacheFolder, name);
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), ReadOptions) : default;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the tariff cache file {Name}", name);
            return default;
        }
    }

    private void WriteCache<T>(string name, T value)
    {
        if (_cacheFolder == null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_cacheFolder);
            File.WriteAllText(Path.Combine(_cacheFolder, name), JsonSerializer.Serialize(value));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not write the tariff cache file {Name}", name);
        }
    }
}
