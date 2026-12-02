using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services;

internal class AppUpdateService
{
    private readonly IAppUpdateApiClient _apiClient;
    private readonly IGracefulShutdownService _shutdownService;
    private readonly ISignalRConnectionService _signalRConnection;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly IAddonSupervisor _supervisor;
    private readonly IAddonRestarter _restarter;
    private readonly IUpdateAttemptLog _attempts;
    private readonly ILogger<AppUpdateService> _logger;
    private readonly SemaphoreSlim _updateLock = new(1, 1);

    private string? _currentVersion;
    private bool _warnedWatchdogOff;

    private static readonly TimeSpan PollingInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan StatusReportInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan SupervisorInfoTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(5);

    private static readonly string[] ConfigFilesToPreserve =
    [
        "appsettings.secrets.all.json",
        "appsettings.secrets.development.json",
        "appsettings.secrets.production.json",
        "appsettings.production.json"
    ];

    public AppUpdateService(
        IAppUpdateApiClient apiClient,
        IGracefulShutdownService shutdownService,
        ISignalRConnectionService signalRConnection,
        WebSynchronisationConfiguration configuration,
        IAddonSupervisor supervisor,
        IAddonRestarter restarter,
        IUpdateAttemptLog attempts,
        ILogger<AppUpdateService> logger)
    {
        _apiClient = apiClient;
        _shutdownService = shutdownService;
        _signalRConnection = signalRConnection;
        _configuration = configuration;
        _supervisor = supervisor;
        _restarter = restarter;
        _attempts = attempts;
        _logger = logger;
    }

    internal void SetCurrentVersionForTest(string version) => _currentVersion = version;

    public void Initialize()
    {
        _currentVersion = ReadVersionFile();
        _logger.LogInformation("App update service initialized. Current version: {Version}", _currentVersion ?? "unknown");

        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            _logger.LogWarning("App update service disabled — HouseId not configured");
            return;
        }

        // Report the running version now, and again every few hours with the add-on's watchdog setting, which the
        // website shows (the Supervisor can be changed without the app noticing).
        if (!string.IsNullOrEmpty(_currentVersion))
        {
            _ = Task.Run(RunStatusReportLoopAsync);
        }

        // Register SignalR handler
        _signalRConnection.On<System.Text.Json.JsonElement>("update-available", async (data) =>
        {
            _logger.LogInformation("Received update-available signal");
            await CheckAndApplyUpdateAsync();
        });

        // Start hourly polling loop
        _ = RunPollingLoopAsync();
    }

    private async Task RunStatusReportLoopAsync()
    {
        CancellationToken shutdownToken = _shutdownService.ShutdownToken;

        while (!shutdownToken.IsCancellationRequested)
        {
            await ReportRunningStatusAsync();

            try
            {
                await Task.Delay(StatusReportInterval, shutdownToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Reports the running version with the add-on's watchdog and boot settings. Outside an add-on, or when the
    /// Supervisor does not answer within a few seconds, it reports the version alone, as an older app did.
    /// </summary>
    internal async Task ReportRunningStatusAsync()
    {
        try
        {
            AddonInfo? addon = null;
            if (_supervisor.IsAddOn)
            {
                using CancellationTokenSource timeout = new(SupervisorInfoTimeout);
                addon = await _supervisor.GetInfoAsync(timeout.Token);
            }

            if (addon?.Watchdog == false && !_warnedWatchdogOff)
            {
                _warnedWatchdogOff = true;
                _logger.LogWarning("This add-on's watchdog is off: Home Assistant will not restart the app if it stops");
            }

            await _apiClient.ReportRunningVersionAsync(_configuration.HouseId, _currentVersion!, addon);
            _logger.LogInformation("Reported running version {Version} (add-on watchdog: {Watchdog}, boot: {Boot})",
                _currentVersion, addon?.Watchdog?.ToString() ?? "unknown", addon?.Boot ?? "unknown");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to report running version");
        }
    }

    private async Task RunPollingLoopAsync()
    {
        CancellationToken shutdownToken = _shutdownService.ShutdownToken;

        try
        {
            await Task.Delay(InitialDelay, shutdownToken);
        }
        catch (TaskCanceledException)
        {
            return;
        }

        while (!shutdownToken.IsCancellationRequested)
        {
            try
            {
                await CheckAndApplyUpdateAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in update polling loop");
            }

            try
            {
                await Task.Delay(PollingInterval, shutdownToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("App update polling loop stopped due to shutdown");
    }

    private async Task CheckAndApplyUpdateAsync()
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
            return;

        try
        {
            string? desiredVersion = await _apiClient.GetDesiredVersionAsync(_configuration.HouseId);

            if (string.IsNullOrEmpty(desiredVersion))
            {
                _logger.LogDebug("No desired version set, skipping update check");
                return;
            }

            if (desiredVersion == _currentVersion)
            {
                _logger.LogDebug("Already running desired version {Version}, acknowledging", desiredVersion);
                await _apiClient.AcknowledgeUpdateAsync(_configuration.HouseId);
                return;
            }

            _logger.LogInformation("Update available: {DesiredVersion} (current: {CurrentVersion})", desiredVersion, _currentVersion);
            await TryApplyUpdateAsync(desiredVersion);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking for updates");
        }
    }

    private async Task TryApplyUpdateAsync(string version)
    {
        if (!await _updateLock.WaitAsync(0))
        {
            _logger.LogWarning("Update already in progress, skipping");
            return;
        }

        try
        {
            // An applied update now restarts the add-on, so a build whose version.txt is not the version asked for
            // would be applied and restarted for ever. Refuse the same version twice within an hour.
            if (_attempts.WasRecentlyApplied(version, out DateTimeOffset appliedAt))
            {
                _logger.LogError(
                    "Version {Version} was already applied at {AppliedAt:u} but the app running now reports {Current}. Not applying it again (that would restart the add-on in a loop); check the build's version.txt",
                    version, appliedAt, _currentVersion ?? "unknown");
                return;
            }

            _logger.LogInformation("Starting update to version {Version}", version);

            // Get download URL
            string? downloadUrl = await _apiClient.GetDownloadUrlAsync(version);
            if (string.IsNullOrEmpty(downloadUrl))
            {
                _logger.LogError("Failed to get download URL for version {Version}", version);
                return;
            }

            string appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string stagingDir = appDir + "-staging";
            string previousDir = appDir + "-previous";

            // Clean up staging dir if it exists from a failed attempt
            if (Directory.Exists(stagingDir))
            {
                Directory.Delete(stagingDir, true);
            }

            // Download and extract zip
            _logger.LogInformation("Downloading update from {Url}", downloadUrl);
            using (HttpClient httpClient = new())
            {
                using Stream zipStream = await httpClient.GetStreamAsync(downloadUrl);
                string tempZipPath = Path.GetTempFileName();

                try
                {
                    using (FileStream fileStream = File.Create(tempZipPath))
                    {
                        await zipStream.CopyToAsync(fileStream);
                    }

                    _logger.LogInformation("Extracting update to {StagingDir}", stagingDir);
                    ZipFile.ExtractToDirectory(tempZipPath, stagingDir);
                }
                finally
                {
                    File.Delete(tempZipPath);
                }
            }

            // Directory swap: current → previous, staging → current
            _logger.LogInformation("Performing directory swap");

            // Remove old previous if it exists
            if (Directory.Exists(previousDir))
            {
                Directory.Delete(previousDir, true);
            }

            // Rename current → previous
            Directory.Move(appDir, previousDir);

            // Rename staging → current
            Directory.Move(stagingDir, appDir);

            _attempts.RecordApplied(version);

            // Copy config files from previous
            foreach (string configFile in ConfigFilesToPreserve)
            {
                string sourcePath = Path.Combine(previousDir, configFile);
                string destPath = Path.Combine(appDir, configFile);

                if (File.Exists(sourcePath) && !File.Exists(destPath))
                {
                    File.Copy(sourcePath, destPath);
                    _logger.LogDebug("Copied config file {File} from previous version", configFile);
                }
            }

            // Acknowledge update
            try
            {
                await _apiClient.AcknowledgeUpdateAsync(_configuration.HouseId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to acknowledge update (non-critical)");
            }

            // Cancel work and wait out the grace period, then ask Home Assistant to restart our add-on, which stops and
            // starts us from the new files. If that is not possible or fails, the app stops itself as it always did
            // (and starts again only if something else restarts the add-on).
            _logger.LogInformation("Update to version {Version} complete, requesting shutdown and restart", version);
            await _shutdownService.RequestShutdownAsync($"Update applied: {version}", async () =>
            {
                AddonRestartOutcome outcome = await _restarter.RequestRestartAsync();
                _logger.LogInformation("Restart after update: {Outcome}; stopping the app now", outcome);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply update to version {Version}", version);
        }
        finally
        {
            _updateLock.Release();
        }
    }

    private static string? ReadVersionFile()
    {
        string versionPath = Path.Combine(AppContext.BaseDirectory, "version.txt");

        if (!File.Exists(versionPath))
            return null;

        try
        {
            return File.ReadAllText(versionPath).Trim();
        }
        catch
        {
            return null;
        }
    }
}
