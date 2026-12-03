using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.apps.Energy.Octopus;

public class OctopusReader : IElectricityRatesReader
{
    private readonly HttpClient _httpClient;
    private readonly OctopusConfiguration _configuration;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private OctopusTariffRates _importRates = new();
    private OctopusTariffRates _exportRates = new();
    private const int _refreshIntervalMinutes = 30;

    // After a refresh in which any side came back with nothing, the next try is this soon rather than in 30 minutes.
    private const int _retryAfterFailureMinutes = 5;

    private DateTime _nextRefreshUtc = DateTime.MinValue;

    // The tariff each side's cached rates were fetched for. A fetch that fails or comes back empty keeps the rates already
    // held for the SAME tariff (they are still Octopus's published rates), but never those of a tariff the account has left.
    private string _importCachedFor = string.Empty;
    private string _exportCachedFor = string.Empty;

    // How far back the cache reaches. A week, because the energy history backfill re-prices the last seven days
    // from these rates wherever the Home Assistant rate sensor was unavailable (EnergyRateHistoryReader). Ten days
    // of half-hourly records is about 480, so the request asks for the API's largest page (1500) to keep the
    // oldest from being cut off: results come newest first.
    private const int CacheDaysBack = 7;

    // The zone the four-rate night window is evaluated in. Local, like PricingSlot and the rest of
    // the battery pipeline, so the synthesised boundaries line up with how they are bucketed.
    private readonly TimeZoneInfo _timeZone;

    public OctopusReader(HttpClient httpClient, OctopusConfiguration configuration)
        : this(httpClient, configuration, TimeZoneInfo.Local)
    {
    }

    // Internal so DI keeps resolving the public constructor; tests pin the zone to cover BST and GMT.
    internal OctopusReader(HttpClient httpClient, OctopusConfiguration configuration, TimeZoneInfo timeZone, TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _timeZone = timeZone;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    // Only the refresh schedule reads it (so a test can move the clock past the cache); the rates themselves are judged against the real clock.
    private readonly TimeProvider _timeProvider;

    private DateTime Now() => _timeProvider.GetUtcNow().UtcDateTime;

    public async Task<EnergyRate> GetCurrentElectricityImportRateAsync()
    {
        await RefreshRatesIfNeeded();

        return _importRates.Results
            .Where(r => r.ValidFrom <= DateTime.UtcNow && (r.ValidTo == null || r.ValidTo > DateTime.UtcNow))
            .FirstOrDefault()?
            .ToEnergyRate() ?? new();
    }

    public async Task<List<EnergyRate>> GetElectricityImportRatesAsync(DateTime from, DateTime to)
    {
        await RefreshRatesIfNeeded();

        return _importRates.Results
            .Where(r => r.ValidFrom < to && (r.ValidTo == null || r.ValidTo > from))
            .Select(r => r.ToEnergyRate()).ToList();
    }

    public async Task<EnergyRate> GetCurrentElectricityExportRateAsync()
    {
        await RefreshRatesIfNeeded();

        return _exportRates.Results
            .Where(r => r.ValidFrom <= DateTime.UtcNow && (r.ValidTo == null || r.ValidTo > DateTime.UtcNow))
            .FirstOrDefault()?
            .ToEnergyRate() ?? new();
    }

    public async Task<List<EnergyRate>> GetElectricityExportRatesAsync(DateTime from, DateTime to)
    {
        await RefreshRatesIfNeeded();

        return _exportRates.Results
            .Where(r => r.ValidFrom < to && (r.ValidTo == null || r.ValidTo > from))
            .Select(r => r.ToEnergyRate()).ToList();
    }


    private async Task RefreshRatesIfNeeded()
    {
        await _semaphore.WaitAsync();
        try
        {
            if (_nextRefreshUtc > Now())
            {
                return;
            }

            AccountInfo? result = await GetAccountInfoAsync();
            if (result == null)
            {
                _nextRefreshUtc = Now().AddMinutes(_retryAfterFailureMinutes);
                return;
            }

            Property currentProperty = result.Properties.Where(p => p.MovedInAt < DateTime.UtcNow && p.MovedOutAt == null).FirstOrDefault() ?? new();

            // Import meter point
            ElectricityMeterPoint importMeterPoint = currentProperty.ElectricityMeterPoints.FirstOrDefault(m => !m.IsExport) ?? new();
            Agreement importAgreement = importMeterPoint.Agreements.LastOrDefault(a => a.ValidFrom < DateTime.UtcNow && (a.ValidTo == null || a.ValidTo > DateTime.UtcNow)) ?? new();

            bool complete = true;

            string importTariffCode = importAgreement.TariffCode;
            if (!string.IsNullOrEmpty(importTariffCode))
            {
                string[] importTariffCodeParts = importTariffCode.Split('-');
                string importProductCode = string.Join('-', importTariffCodeParts[2..^1]);
                OctopusTariffRates? fetched = await GetTariffRatesAsync(importProductCode, importTariffCode, allowFourRate: true);
                (_importRates, _importCachedFor, bool gotImport) = Keep(_importRates, _importCachedFor, fetched, importTariffCode);
                complete &= gotImport;
            }

            // Export meter point
            ElectricityMeterPoint exportMeterPoint = currentProperty.ElectricityMeterPoints.FirstOrDefault(m => m.IsExport) ?? new();
            Agreement exportAgreement = exportMeterPoint.Agreements.LastOrDefault(a => a.ValidFrom < DateTime.UtcNow && (a.ValidTo == null || a.ValidTo > DateTime.UtcNow)) ?? new();

            string exportTariffCode = exportAgreement.TariffCode;
            if (!string.IsNullOrEmpty(exportTariffCode))
            {
                string[] exportTariffCodeParts = exportTariffCode.Split('-');
                string exportProductCode = string.Join('-', exportTariffCodeParts[2..^1]);
                OctopusTariffRates? fetched = await GetTariffRatesAsync(exportProductCode, exportTariffCode, allowFourRate: false);
                (_exportRates, _exportCachedFor, bool gotExport) = Keep(_exportRates, _exportCachedFor, fetched, exportTariffCode);
                complete &= gotExport;
            }

            _nextRefreshUtc = Now().AddMinutes(complete ? _refreshIntervalMinutes : _retryAfterFailureMinutes);
        }
        finally
        {
            _semaphore.Release();
        }

    }

    /// <summary>
    /// What a side's cache becomes after a fetch. A fetch that failed (null) or came back with no rates must not replace
    /// rates already held for the same tariff: it used to, and one failed export call at 20:59 UTC on 2026-12-02 made the
    /// reader answer "no export rates" for half an hour, which the controller and the push service priced as 0p
    /// (HOME-ASSISTANT.md gotcha 48). A different tariff takes whatever it gets, empty included, so rates of a tariff the
    /// account has left are not served as the new one's. The last value says whether the fetch itself gave rates.
    /// </summary>
    private static (OctopusTariffRates Rates, string CachedFor, bool Fetched) Keep(
        OctopusTariffRates current, string cachedFor, OctopusTariffRates? fetched, string tariffCode)
    {
        bool gaveRates = fetched?.Results.Count > 0;
        if (gaveRates || cachedFor != tariffCode)
        {
            return (fetched ?? new OctopusTariffRates(), tariffCode, gaveRates);
        }

        return (current, cachedFor, false);
    }

    private async Task<AccountInfo?> GetAccountInfoAsync()
    {
        if (string.IsNullOrWhiteSpace(_configuration?.AccountId) || string.IsNullOrWhiteSpace(_configuration?.Token))
        {
            return null;
        }

        string requestUri = $"https://api.octopus.energy/v1/accounts/{_configuration.AccountId}/";

        // Basic Auth: username is _token, password is empty
        string authValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_configuration?.Token}:"));
        using HttpResponseMessage response = await SendWithRetriesAsync(() =>
        {
            HttpRequestMessage request = new(HttpMethod.Get, requestUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", authValue);
            return request;
        });
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        string json = await response.Content.ReadAsStringAsync();
        JsonSerializerOptions options = new()
        {
            PropertyNameCaseInsensitive = true
        };

        return JsonSerializer.Deserialize<AccountInfo>(json, options);
    }

    /// <summary>
    /// Rates for a tariff over the window the cache covers (a week back to three days ahead).
    ///
    /// <c>standard-unit-rates</c> is tried first: it is the only source for ordinary tariffs, including
    /// export, and for the old INTELLI-FIX tariff, which encoded its cheap window as time-bounded
    /// records. The four-rate EV tariffs (IOG-SMB-*) have no such link, so when it yields nothing
    /// and <paramref name="allowFourRate"/> is set we synthesise records from day-unit-rates and
    /// night-unit-rates instead - see <see cref="FourRateTariff"/>.
    ///
    /// <paramref name="allowFourRate"/> is import-only: export must behave exactly as before, so a
    /// transient empty answer for OUTGOING-VAR is not turned into a request for endpoints it
    /// does not have.
    /// </summary>
    private async Task<OctopusTariffRates?> GetTariffRatesAsync(string productCode, string tariffCode, bool allowFourRate)
    {
        if (string.IsNullOrWhiteSpace(productCode) || string.IsNullOrWhiteSpace(tariffCode))
        {
            return null;
        }

        DateTime from = DateTime.UtcNow.AddDays(-CacheDaysBack);
        DateTime to = DateTime.UtcNow.AddDays(3);

        OctopusTariffRates? standard = await GetRatesAsync(productCode, tariffCode, "standard-unit-rates", from, to);
        if (standard?.Results.Count > 0 || !allowFourRate)
        {
            return standard;
        }

        OctopusTariffRates? day = await GetRatesAsync(productCode, tariffCode, "day-unit-rates", from, to);
        OctopusTariffRates? night = await GetRatesAsync(productCode, tariffCode, "night-unit-rates", from, to);
        if (day == null || night == null || day.Results.Count == 0 || night.Results.Count == 0)
        {
            // Not a four-rate tariff either (or Octopus is down): report what we had, which is nothing.
            return standard;
        }

        return new OctopusTariffRates
        {
            Results = FourRateTariff.Synthesise(day.Results, night.Results, from, to, _timeZone)
        };
    }

    private async Task<OctopusTariffRates?> GetRatesAsync(string productCode, string tariffCode, string rateType, DateTime from, DateTime to)
    {
        string periodFrom = from.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        string periodTo = to.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        string requestUri = $"https://api.octopus.energy/v1/products/{productCode}/electricity-tariffs/{tariffCode}/{rateType}/?period_from={periodFrom}&period_to={periodTo}&page_size=1500";

        using HttpResponseMessage response = await SendWithRetriesAsync(() => new HttpRequestMessage(HttpMethod.Get, requestUri));
        if (!response.IsSuccessStatusCode)
            return null;

        string json = await response.Content.ReadAsStringAsync();
        JsonSerializerOptions options = new()
        {
            PropertyNameCaseInsensitive = true
        };

        return JsonSerializer.Deserialize<OctopusTariffRates>(json, options);
    }

    private const int _transientRetries = 2;
    private const int _transientRetryDelayMs = 300;

    private static bool IsTransient(HttpStatusCode status) =>
        status == HttpStatusCode.Gone || status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    /// <summary>
    /// Octopus's public API answers 410 Gone, 429 or a 5xx for a request that works a moment later (about 1 in 5; HOME-ASSISTANT.md
    /// gotcha 46), so those are asked again, briefly, before a call is given up on. Anything else (a 404 for an endpoint a tariff
    /// does not have) is an answer. The caller disposes the response.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRetriesAsync(Func<HttpRequestMessage> makeRequest)
    {
        HttpResponseMessage response = await _httpClient.SendAsync(makeRequest());
        for (int retry = 1; retry <= _transientRetries && IsTransient(response.StatusCode); retry++)
        {
            response.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(_transientRetryDelayMs * retry));
            response = await _httpClient.SendAsync(makeRequest());
        }

        return response;
    }
}
