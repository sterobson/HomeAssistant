using Microsoft.AspNetCore.SignalR.Client;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services;

/// <summary>
/// Manages a single shared SignalR connection for the application
/// </summary>
internal interface ISignalRConnectionService
{
    /// <summary>
    /// Fired when the connection is restored after a disconnection.
    /// Consumers should refresh any data they may have missed.
    /// </summary>
    event Func<Task>? ConnectionRestored;

    /// <summary>
    /// Starts the SignalR connection (negotiate, connect, add to group).
    /// Safe to call multiple times — only the first call connects.
    /// </summary>
    Task StartAsync();

    /// <summary>
    /// Registers a handler for a SignalR message. Can be called before or after StartAsync.
    /// Handlers are permanently registered and replayed onto any new connection.
    /// </summary>
    void On<T>(string methodName, Func<T, Task> handler);
}

internal class SignalRConnectionService : ISignalRConnectionService
{
    private readonly ILogger<SignalRConnectionService> _logger;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly HttpClient _httpClient;
    private readonly CancellationToken _shutdownToken;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly List<HandlerRegistration> _handlerRegistry = new();
    private readonly object _handlerLock = new();

    private static readonly int[] ReconnectBackoffSeconds = [5, 10, 30, 60];

    private HubConnection? _hubConnection;
    private bool _started;
    private bool _isReconnecting;

    public event Func<Task>? ConnectionRestored;

    public SignalRConnectionService(
        ILogger<SignalRConnectionService> logger,
        WebSynchronisationConfiguration configuration,
        HttpClient httpClient,
        CancellationToken shutdownToken = default)
    {
        _logger = logger;
        _configuration = configuration;
        _httpClient = httpClient;
        _shutdownToken = shutdownToken;
    }

    /// <summary>How many handlers are registered (for tests: a reload must not leave the old instance's behind).</summary>
    internal int RegisteredHandlerCount
    {
        get
        {
            lock (_handlerLock)
            {
                return _handlerRegistry.Count;
            }
        }
    }

    /// <summary>How many <see cref="ConnectionRestored"/> subscribers there are (for tests).</summary>
    internal int ConnectionRestoredHandlerCount => ConnectionRestored?.GetInvocationList().Length ?? 0;

    public void On<T>(string methodName, Func<T, Task> handler) => AddHandler(methodName, handler);

    /// <summary>
    /// Registers a handler like <see cref="On{T}"/> and returns what removes it again, from the registry and from the live
    /// connection. The per-app facade (<see cref="AppScopedSignalRConnection"/>) disposes these when the app instance
    /// that registered them is unloaded: this connection is shared by every instance NetDaemon creates, so without removal
    /// each in-process reload left the old instance's handlers answering every message too (HOME-ASSISTANT.md gotcha 58).
    /// </summary>
    internal IDisposable AddHandler<T>(string methodName, Func<T, Task> handler)
    {
        HandlerRegistration registration = new(hub => hub.On(methodName, handler));

        lock (_handlerLock)
        {
            // Always store in the permanent registry
            _handlerRegistry.Add(registration);

            if (_hubConnection != null)
            {
                // Connection already exists — also register directly
                registration.Attach(_hubConnection);
                _logger.LogDebug("Registered handler for '{MethodName}' on live connection", methodName);
            }
            else
            {
                _logger.LogDebug("Queued handler for '{MethodName}' (connection not yet established)", methodName);
            }
        }

        return new RemoveHandler(this, registration);
    }

    private void Remove(HandlerRegistration registration)
    {
        lock (_handlerLock)
        {
            _handlerRegistry.Remove(registration);
            registration.Detach();
        }
    }

    /// <summary>One handler, kept so it can be put on each new hub connection and taken off again.</summary>
    private sealed class HandlerRegistration(Func<HubConnection, IDisposable> register)
    {
        private IDisposable? _live;

        public void Attach(HubConnection hub)
        {
            _live?.Dispose();
            _live = register(hub);
        }

        public void Detach()
        {
            _live?.Dispose();
            _live = null;
        }
    }

    private sealed class RemoveHandler(SignalRConnectionService owner, HandlerRegistration registration) : IDisposable
    {
        private int _removed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _removed, 1) == 0)
            {
                owner.Remove(registration);
            }
        }
    }

    public async Task StartAsync()
    {
        await _startLock.WaitAsync();
        try
        {
            if (_started)
            {
                return;
            }

            await ConnectAsync();
            _started = true;
        }
        finally
        {
            _startLock.Release();
        }
    }

    private async Task ConnectAsync()
    {
        if (string.IsNullOrEmpty(_configuration.HouseId) || string.IsNullOrEmpty(_configuration.ScheduleApiUrl))
        {
            _logger.LogWarning("SignalR not configured — HouseId or ScheduleApiUrl missing");
            return;
        }

        try
        {
            _logger.LogDebug("Negotiating SignalR connection for house {HouseId}", _configuration.HouseId);

            string connectionInfoJson = await NegotiateAsync();

            using JsonDocument doc = JsonDocument.Parse(connectionInfoJson);
            JsonElement root = doc.RootElement;

            if (!root.TryGetProperty("url", out JsonElement urlElement) ||
                !root.TryGetProperty("accessToken", out JsonElement tokenElement))
            {
                _logger.LogError("SignalR connection info missing required properties (url or accessToken)");
                return;
            }

            string hubUrl = urlElement.GetString() ?? string.Empty;
            string accessToken = tokenElement.GetString() ?? string.Empty;

            if (string.IsNullOrEmpty(hubUrl) || string.IsNullOrEmpty(accessToken))
            {
                _logger.LogError("SignalR connection info contains empty url or accessToken");
                return;
            }

            HubConnection hub = BuildHubConnection(hubUrl, accessToken);

            // Register all handlers from the permanent registry
            lock (_handlerLock)
            {
                _hubConnection = hub;
                foreach (HandlerRegistration registration in _handlerRegistry)
                {
                    registration.Attach(hub);
                }
            }

            WireHubEvents(hub);

            await hub.StartAsync();
            _logger.LogInformation("Connected to SignalR (house {HouseId}, ConnectionId: {ConnectionId})",
                _configuration.HouseId, hub.ConnectionId);

            if (!string.IsNullOrEmpty(hub.ConnectionId))
            {
                try
                {
                    await AddToGroupAsync(hub.ConnectionId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to add connection to group — will rely on fallback");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error connecting to SignalR for house {HouseId}", _configuration.HouseId);
        }
    }

    private HubConnection BuildHubConnection(string hubUrl, string accessToken)
    {
        return new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(accessToken);
            })
            .WithAutomaticReconnect()
            .Build();
    }

    private void WireHubEvents(HubConnection hub)
    {
        hub.Closed += async (Exception? error) =>
        {
            if (error != null)
            {
                _logger.LogError(error, "SignalR connection closed with error");
            }
            else
            {
                _logger.LogWarning("SignalR connection closed");
            }

            // Auto-reconnect has given up — start the resilient reconnect loop
            _ = Task.Run(() => ReconnectLoopAsync());
        };

        hub.Reconnecting += (Exception? error) =>
        {
            _logger.LogWarning(error, "SignalR connection lost, attempting automatic reconnect");
            return Task.CompletedTask;
        };

        hub.Reconnected += async (string? connectionId) =>
        {
            _logger.LogInformation("SignalR auto-reconnected with connection ID: {ConnectionId}", connectionId);

            if (!string.IsNullOrEmpty(connectionId))
            {
                try
                {
                    await AddToGroupAsync(connectionId);
                    _logger.LogInformation("Successfully re-added to SignalR group after auto-reconnection");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to re-add to SignalR group after auto-reconnection");
                }
            }

            // Even brief disconnections can miss messages — notify consumers
            await FireConnectionRestoredAsync();
        };
    }

    private async Task ReconnectLoopAsync()
    {
        if (_isReconnecting)
        {
            _logger.LogDebug("Reconnect loop already running, skipping");
            return;
        }

        _isReconnecting = true;
        int attempt = 0;

        try
        {
            _logger.LogWarning("Starting resilient reconnect loop for house {HouseId}", _configuration.HouseId);

            while (!_shutdownToken.IsCancellationRequested)
            {
                int backoffIndex = Math.Min(attempt, ReconnectBackoffSeconds.Length - 1);
                int delaySeconds = ReconnectBackoffSeconds[backoffIndex];
                attempt++;

                _logger.LogInformation("Reconnect attempt {Attempt} in {Delay}s", attempt, delaySeconds);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _shutdownToken);
                }
                catch (TaskCanceledException)
                {
                    _logger.LogInformation("Reconnect loop cancelled due to shutdown");
                    return;
                }

                try
                {
                    // Dispose old connection
                    HubConnection? oldHub;
                    lock (_handlerLock)
                    {
                        oldHub = _hubConnection;
                        _hubConnection = null;
                    }

                    if (oldHub != null)
                    {
                        try
                        {
                            await oldHub.DisposeAsync();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Error disposing old hub connection (non-critical)");
                        }
                    }

                    // Re-negotiate for a fresh token
                    _logger.LogDebug("Re-negotiating SignalR connection for attempt {Attempt}", attempt);
                    string connectionInfoJson = await NegotiateAsync();

                    using JsonDocument doc = JsonDocument.Parse(connectionInfoJson);
                    JsonElement root = doc.RootElement;

                    if (!root.TryGetProperty("url", out JsonElement urlElement) ||
                        !root.TryGetProperty("accessToken", out JsonElement tokenElement))
                    {
                        _logger.LogWarning("Reconnect attempt {Attempt}: negotiate response missing url or accessToken", attempt);
                        continue;
                    }

                    string hubUrl = urlElement.GetString() ?? string.Empty;
                    string accessToken = tokenElement.GetString() ?? string.Empty;

                    if (string.IsNullOrEmpty(hubUrl) || string.IsNullOrEmpty(accessToken))
                    {
                        _logger.LogWarning("Reconnect attempt {Attempt}: negotiate response has empty url or accessToken", attempt);
                        continue;
                    }

                    // Build new connection and replay all handlers
                    HubConnection newHub = BuildHubConnection(hubUrl, accessToken);

                    lock (_handlerLock)
                    {
                        _hubConnection = newHub;
                        foreach (HandlerRegistration registration in _handlerRegistry)
                        {
                            registration.Attach(newHub);
                        }
                    }

                    WireHubEvents(newHub);

                    await newHub.StartAsync();
                    _logger.LogInformation("Reconnect attempt {Attempt} succeeded (ConnectionId: {ConnectionId})",
                        attempt, newHub.ConnectionId);

                    // Re-add to group
                    if (!string.IsNullOrEmpty(newHub.ConnectionId))
                    {
                        try
                        {
                            await AddToGroupAsync(newHub.ConnectionId);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to add reconnected connection to group");
                        }
                    }

                    // Notify consumers to refresh their data
                    await FireConnectionRestoredAsync();

                    _logger.LogInformation("SignalR resilient reconnection complete for house {HouseId}", _configuration.HouseId);
                    return; // Success — exit the loop
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Reconnect attempt {Attempt} failed, will retry", attempt);
                }
            }
        }
        finally
        {
            _isReconnecting = false;
        }
    }

    private async Task FireConnectionRestoredAsync()
    {
        if (ConnectionRestored != null)
        {
            try
            {
                await ConnectionRestored.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in ConnectionRestored handler");
            }
        }
    }

    private async Task<string> NegotiateAsync()
    {
        HttpResponseMessage response = await _httpClient.PostAsync(
            $"/api/signalr/negotiate?houseId={_configuration.HouseId}", null);
        response.EnsureSuccessStatusCode();

        string connectionInfo = await response.Content.ReadAsStringAsync();
        _logger.LogDebug("Successfully negotiated SignalR connection for house {HouseId}", _configuration.HouseId);
        return connectionInfo;
    }

    private async Task AddToGroupAsync(string connectionId)
    {
        _logger.LogInformation("Adding connection {ConnectionId} to group for house {HouseId}",
            connectionId, _configuration.HouseId);

        HttpResponseMessage response = await _httpClient.PostAsync(
            $"/api/signalr/add-to-group?houseId={_configuration.HouseId}&connectionId={connectionId}", null);
        response.EnsureSuccessStatusCode();

        _logger.LogDebug("Successfully added connection to SignalR group for house {HouseId}", _configuration.HouseId);
    }
}

/// <summary>
/// The SignalR connection as one app instance sees it. The real connection is one for the whole process and outlives
/// NetDaemon's app instances: when Home Assistant's connection drops, NetDaemon unloads every app and loads fresh ones in
/// the same process, and a handler an unloaded instance registered stayed on the shared connection for good, answering every
/// later message with a controller that was supposed to be gone (a "schedules updated" message ran the heating twice, the
/// hourly rules refresh ran the battery controller twice; 2026-12-03 after the 17:35 reload, HOME-ASSISTANT.md gotcha 58).
/// This facade is registered per scope, remembers what its instance registered and takes all of it off when the scope is
/// disposed. A message that arrives in the moment between the scope being disposed and the handler going is ignored.
/// </summary>
internal sealed class AppScopedSignalRConnection(SignalRConnectionService inner) : ISignalRConnectionService, IDisposable
{
    private readonly object _lock = new();
    private readonly List<IDisposable> _handlers = [];
    private readonly List<Func<Task>> _restoredHandlers = [];
    private volatile bool _disposed;

    public event Func<Task>? ConnectionRestored
    {
        add
        {
            if (value == null)
            {
                return;
            }

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _restoredHandlers.Add(value);
            }

            inner.ConnectionRestored += value;
        }
        remove
        {
            if (value == null)
            {
                return;
            }

            lock (_lock)
            {
                _restoredHandlers.Remove(value);
            }

            inner.ConnectionRestored -= value;
        }
    }

    public Task StartAsync() => inner.StartAsync();

    public void On<T>(string methodName, Func<T, Task> handler)
    {
        Func<T, Task> guarded = message => _disposed ? Task.CompletedTask : handler(message);

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _handlers.Add(inner.AddHandler(methodName, guarded));
        }
    }

    public void Dispose()
    {
        List<IDisposable> handlers;
        List<Func<Task>> restored;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            handlers = [.. _handlers];
            restored = [.. _restoredHandlers];
            _handlers.Clear();
            _restoredHandlers.Clear();
        }

        foreach (IDisposable handler in handlers)
        {
            handler.Dispose();
        }

        foreach (Func<Task> handler in restored)
        {
            inner.ConnectionRestored -= handler;
        }
    }
}
