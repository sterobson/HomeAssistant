using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Notifications;

/// <summary>Asks for the push send key to be fetched again, when something in a request says the one held is missing or refused.</summary>
public interface IPushKeyRefresher
{
    /// <summary>Fetches the key unless one was fetched very recently. Never throws.</summary>
    Task RefreshAsync();
}

public interface IPushKeyApiClient
{
    /// <summary>The house's push send key encrypted to this app's public key (base64), or null: none reported yet, <c>PushSendKey</c> unset, or it could not be read.</summary>
    Task<string?> GetEncryptedKeyAsync(string houseId);
}

/// <summary>The Functions app's <c>push-key</c> endpoint.</summary>
public class PushKeyApiClient : IPushKeyApiClient
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _httpClient;
    private readonly ILogger<PushKeyApiClient> _logger;

    public PushKeyApiClient(HttpClient httpClient, ILogger<PushKeyApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<string?> GetEncryptedKeyAsync(string houseId)
    {
        try
        {
            HttpResponseMessage response = await _httpClient.GetAsync($"/api/push-key?houseId={Uri.EscapeDataString(houseId)}");

            // 404: the Functions app has no public key from this app yet, or no PushSendKey (or is older than this endpoint).
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("The Functions app has no push key for this house yet ({Status})", (int)response.StatusCode);
                return null;
            }

            return JsonSerializer.Deserialize<PushKeyResponse>(await response.Content.ReadAsStringAsync(), _jsonOptions)?.EncryptedKey;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not ask the Functions app for the push send key");
            return null;
        }
    }

    private sealed class PushKeyResponse
    {
        public string? EncryptedKey { get; set; }
    }
}

/// <summary>
/// Gets the house's push send key from the Functions app (<c>push-key</c>), decrypts it with the app's private key and hands it
/// to <see cref="PushKeyStore"/>. Fetches at start-up, whenever the SignalR connection comes back, when the Functions app says
/// <c>push-key-changed</c> (it does after this app reports a new public key), every <see cref="FetchInterval"/> (so a rotated
/// <c>PushSendKey</c>, which nothing announces, still arrives), and, rate-limited to one a <see cref="MinimumGap"/>, when a
/// send finds no key or one the Functions app refuses. Nothing here is fatal: a key that cannot be fetched or decrypted (a
/// public key from before a lost cache folder; the next status report makes the Functions app announce the new one) leaves the
/// app as it was, and nothing it holds is logged.
/// </summary>
internal class PushKeyService : IPushKeyRefresher
{
    public static readonly TimeSpan FetchInterval = TimeSpan.FromMinutes(30);

    public static readonly TimeSpan MinimumGap = TimeSpan.FromMinutes(5);

    private readonly IPushKeyApiClient _api;
    private readonly IAppDecryptor _decryptor;
    private readonly PushKeyStore _store;
    private readonly ISignalRConnectionService? _signalR;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PushKeyService> _logger;
    private readonly IGracefulShutdownService _shutdownService;
    private readonly System.Threading.SemaphoreSlim _lock = new(1, 1);
    private DateTimeOffset _lastFetch = DateTimeOffset.MinValue;
    private bool _warnedUndecryptable;
    private bool _started;

    public PushKeyService(IPushKeyApiClient api, IAppDecryptor decryptor, PushKeyStore store, ISignalRConnectionService? signalR,
        WebSynchronisationConfiguration configuration, TimeProvider timeProvider, ILogger<PushKeyService> logger,
        IGracefulShutdownService shutdownService)
    {
        _api = api;
        _decryptor = decryptor;
        _store = store;
        _signalR = signalR;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _logger = logger;
        _shutdownService = shutdownService;
    }

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;

        _signalR?.On<JsonElement>("push-key-changed", _ => FetchAsync());
        if (_signalR != null)
        {
            // An announcement made while the connection was down would otherwise wait for the next restart.
            _signalR.ConnectionRestored += FetchAsync;
        }

        // A timer of its own, not the NetDaemon scheduler: this is a singleton (the client that sends shares it), and that scheduler is scoped.
        _ = Task.Run(async () =>
        {
            await FetchAsync();

            using PeriodicTimer timer = new(FetchInterval, _timeProvider);
            try
            {
                // On a house's very first start the Functions app may announce its key before this app's SignalR connection is up, and
                // a first connection raises no ConnectionRestored: one more look a minute on, while there is still no key.
                if (_store.Source == "none")
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), _shutdownService.ShutdownToken);
                    await FetchAsync();
                }

                while (await timer.WaitForNextTickAsync(_shutdownService.ShutdownToken))
                {
                    await FetchAsync();
                }
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
        });
    }

    public async Task RefreshAsync()
    {
        if (_timeProvider.GetUtcNow() - _lastFetch >= MinimumGap)
        {
            await FetchAsync();
        }
    }

    /// <summary>Fetches and keeps the key. Never throws.</summary>
    internal async Task FetchAsync()
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            return;
        }

        // Queued, not skipped: an announcement that arrives while another fetch is under way (one that began before the Functions
        // app had this app's public key) must still be answered.
        await _lock.WaitAsync();
        try
        {
            _lastFetch = _timeProvider.GetUtcNow();
            string? encrypted = await _api.GetEncryptedKeyAsync(_configuration.HouseId);
            if (string.IsNullOrEmpty(encrypted))
            {
                return;
            }

            string? key = _decryptor.TryDecrypt(encrypted);
            if (string.IsNullOrWhiteSpace(key))
            {
                if (!_warnedUndecryptable)
                {
                    _warnedUndecryptable = true;
                    _logger.LogInformation("The push send key from the Functions app was made for an older public key of this app; it will be fetched again once the new one is reported");
                }

                return;
            }

            _warnedUndecryptable = false;
            await _store.SetWebKeyAsync(key);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching the push send key");
        }
        finally
        {
            _lock.Release();
        }
    }
}
