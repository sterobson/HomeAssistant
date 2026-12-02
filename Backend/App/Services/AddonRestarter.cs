using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services;

/// <summary>What <see cref="IAddonRestarter.RequestRestartAsync"/> did.</summary>
internal enum AddonRestartOutcome
{
    /// <summary>Not running as an add-on, so nothing could be asked. The caller stops the app, as it always did.</summary>
    NotAnAddOn,

    /// <summary>The Supervisor refused, did not answer in time, or could not be reached. The caller stops the app.</summary>
    RequestFailed,

    /// <summary>The Supervisor accepted the restart but the app was still running afterwards. The caller stops the app.</summary>
    AcceptedButStillRunning,

    /// <summary>A restart was already requested by this process; nothing more was sent.</summary>
    AlreadyRequested
}

/// <summary>Asks Home Assistant to restart the add-on the app runs in, so that a new build is started after an update.</summary>
internal interface IAddonRestarter
{
    /// <summary>
    /// Sends the restart request, at most once per process. Never throws: every way it can fail is an outcome the
    /// caller answers by stopping the app (which is what the update did before this existed).
    /// </summary>
    Task<AddonRestartOutcome> RequestRestartAsync();
}

/// <summary>
/// Nothing starts the app again once an update has stopped it: the Supervisor's watchdog is not relied on, since
/// whether it restarts an add-on that exits cleanly is not established. So after swapping the folders, the app asks
/// the Supervisor to restart its own add-on, which stops it and starts it again from the new files.
///
/// The request is sent <b>once</b> (CLAUDE.md → Conventions: a command that must not be repeated is sent once and
/// confirmed, not through the retrying <c>IHaContext</c>). Success normally never comes back to us, because the
/// Supervisor stops this process while it is still answering. If it comes back, or fails, the caller stops the app
/// itself, so the worst case is today's behaviour. Whether the Supervisor restarts it afterwards is then up to its
/// watchdog.
/// </summary>
internal sealed class AddonRestarter(IAddonSupervisor supervisor, ILogger<AddonRestarter> logger, Func<TimeSpan, Task>? delay = null) : IAddonRestarter
{
    /// <summary>How long to wait for the Supervisor to answer. A restart answers only once the add-on is back up.</summary>
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long to leave the Supervisor to stop this process after it accepted the request.</summary>
    internal static readonly TimeSpan StopWait = TimeSpan.FromSeconds(60);

    private readonly Func<TimeSpan, Task> _delay = delay ?? (span => Task.Delay(span));
    private int _requested;

    public async Task<AddonRestartOutcome> RequestRestartAsync()
    {
        if (Interlocked.Exchange(ref _requested, 1) != 0)
        {
            logger.LogWarning("A restart of the add-on has already been requested; not asking again");
            return AddonRestartOutcome.AlreadyRequested;
        }

        if (!supervisor.IsAddOn)
        {
            logger.LogInformation("Not running as a Home Assistant add-on, so there is nothing to ask to restart us; stopping the app instead");
            return AddonRestartOutcome.NotAnAddOn;
        }

        // Logged before the request: if it works, this process is killed before it can say anything afterwards.
        logger.LogInformation("Asking the Supervisor to restart this add-on so the new version starts");

        try
        {
            using CancellationTokenSource timeout = new(RequestTimeout);
            await supervisor.RestartAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning("The Supervisor did not restart the add-on ({Error}); stopping the app instead", ex.Message);
            return AddonRestartOutcome.RequestFailed;
        }

        logger.LogInformation("The Supervisor accepted the restart; waiting up to {Seconds:0} s for it to stop this process", StopWait.TotalSeconds);
        await _delay(StopWait);
        logger.LogWarning("Still running after the Supervisor accepted the restart; stopping the app instead");
        return AddonRestartOutcome.AcceptedButStillRunning;
    }
}
