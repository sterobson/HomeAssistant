using Microsoft.Extensions.Hosting;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services;

public interface IGracefulShutdownService
{
    CancellationToken ShutdownToken { get; }

    /// <summary>
    /// Cancels <see cref="ShutdownToken"/>, waits out the grace period and stops the application.
    /// </summary>
    /// <param name="reason">For the log.</param>
    /// <param name="beforeStopping">
    /// Runs once the grace period is over and just before the application is stopped (the restart after an update asks
    /// the Supervisor here). Whatever it does or throws, the application is then stopped.
    /// </param>
    Task RequestShutdownAsync(string reason, Func<Task>? beforeStopping = null);
}

internal class GracefulShutdownService : IGracefulShutdownService
{
    private readonly IHostApplicationLifetime _appLifetime;
    private readonly ILogger<GracefulShutdownService> _logger;
    private readonly CancellationTokenSource _shutdownCts = new();
    private static readonly TimeSpan ShutdownGracePeriod = TimeSpan.FromSeconds(10);

    public CancellationToken ShutdownToken => _shutdownCts.Token;

    public GracefulShutdownService(
        IHostApplicationLifetime appLifetime,
        ILogger<GracefulShutdownService> logger)
    {
        _appLifetime = appLifetime;
        _logger = logger;
    }

    public async Task RequestShutdownAsync(string reason, Func<Task>? beforeStopping = null)
    {
        if (_shutdownCts.IsCancellationRequested)
        {
            _logger.LogDebug("Shutdown already requested, ignoring duplicate request: {Reason}", reason);
            return;
        }

        _logger.LogInformation("Graceful shutdown requested: {Reason}. Waiting {GracePeriod}s for in-flight operations to complete...",
            reason, ShutdownGracePeriod.TotalSeconds);

        _shutdownCts.Cancel();

        await Task.Delay(ShutdownGracePeriod);

        if (beforeStopping != null)
        {
            try
            {
                await beforeStopping();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The step before stopping failed; stopping anyway");
            }
        }

        _logger.LogInformation("Grace period elapsed, stopping application");
        _appLifetime.StopApplication();
    }
}

/// <summary>
/// The shutdown service as one app instance sees it: <see cref="ShutdownToken"/> is cancelled when the whole app shuts down,
/// <b>and</b> when this instance's scope is disposed. NetDaemon unloads and reloads every app inside the same process when
/// Home Assistant's connection drops (a Supervisor restart, 2026-12-03 17:35), and the background loops of the unloaded
/// instances (<c>Task.Run</c>, <c>Task.Delay</c>, <c>Timer</c>) watched only the process-wide token, so they carried on beside
/// the new ones: readings stored in pairs, two hourly pushes, two rules refreshes (HOME-ASSISTANT.md gotcha 58). Every scoped
/// service takes this in place of the process-wide one, so each loop that already stops on <see cref="ShutdownToken"/> now stops
/// on a reload too, with no change to the loop. Disposal only cancels: NetDaemon waits about 3 seconds for an app to unload, so
/// nothing here waits for a loop to finish.
/// </summary>
internal sealed class AppScopeShutdownService : IGracefulShutdownService, IDisposable
{
    private readonly GracefulShutdownService _processWide;
    private readonly CancellationTokenSource _cts;

    public AppScopeShutdownService(GracefulShutdownService processWide)
    {
        _processWide = processWide;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(processWide.ShutdownToken);
    }

    public CancellationToken ShutdownToken => _cts.Token;

    public Task RequestShutdownAsync(string reason, Func<Task>? beforeStopping = null) =>
        _processWide.RequestShutdownAsync(reason, beforeStopping);

    public void Dispose()
    {
        try
        {
            _cts.Cancel();
        }
        catch (AggregateException)
        {
            // A callback registered on the token threw. The token is cancelled either way; the scope must still go.
        }

        // The source is deliberately not disposed: a loop that is still winding down reads ShutdownToken after this, and a
        // disposed source throws from its token. What it keeps alive is one small registration on the process-wide token
        // per reload, and reloads are rare.
    }
}
