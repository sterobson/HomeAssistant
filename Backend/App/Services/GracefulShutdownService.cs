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
