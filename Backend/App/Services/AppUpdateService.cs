using HomeAssistant.Shared;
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
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _updateLock = new(1, 1);

    private string? _currentVersion;
    private bool _warnedWatchdogOff;
    private string _installFolder = AppContext.BaseDirectory;
    private InstallFingerprint _installAtStart = new(null, null, null);
    private string? _filesReplacedDiskVersion;
    private bool _updateApplied;
    private int _failedAttempts;
    private DateTimeOffset _noPollBefore = DateTimeOffset.MinValue;

    /// <summary>
    /// How often the desired version is read, whether or not a signal came. The signal is what makes a website update start
    /// within seconds; this is what makes one start at all when the signal is lost (a dropped connection, a message the
    /// messaging service did not deliver). It was an hour, and a lost signal cost the owner that hour.
    /// </summary>
    internal static readonly TimeSpan PollingInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StatusReportInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan SupervisorInfoTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan InstalledFilesInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProgressReportTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the poll leaves a failing update alone, by consecutive failure: the poll is now frequent, and an update
    /// that cannot be applied would otherwise download the zip and log an error every two minutes. A signal (a person
    /// pressing the button again) is never held back by this.
    /// </summary>
    internal static readonly TimeSpan[] FailureBackoff =
    [
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)
    ];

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
        ILogger<AppUpdateService> logger,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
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

    /// <summary>Points the installed-files check at a folder and takes its fingerprint as "how the files were at start-up".</summary>
    internal void SetInstallFolderForTest(string folder)
    {
        _installFolder = folder;
        _installAtStart = InstalledFiles.Read(folder);
    }

    internal string? FilesReplacedDiskVersion => _filesReplacedDiskVersion;

    public void Initialize()
    {
        _currentVersion = ReadVersionFile();
        _installAtStart = InstalledFiles.Read(_installFolder);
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
            _ = Task.Run(RunInstalledFilesLoopAsync);
        }

        // Register SignalR handler. A signal is a person pressing the button, so it is never held back by the poll's back-off.
        _signalRConnection.On<System.Text.Json.JsonElement>("update-available", async (data) =>
        {
            _logger.LogInformation("Received update-available signal");
            await CheckAndApplyUpdateAsync(fromSignal: true);
        });

        // A signal sent while the connection was down is gone for good: look once the connection is back.
        _signalRConnection.ConnectionRestored += async () =>
        {
            _logger.LogInformation("SignalR connection restored, checking for a requested update");
            await CheckAndApplyUpdateAsync(fromSignal: true);
        };

        // Poll as the backstop for a lost signal
        _ = RunPollingLoopAsync();
    }

    private async Task RunInstalledFilesLoopAsync()
    {
        CancellationToken shutdownToken = _shutdownService.ShutdownToken;

        while (!shutdownToken.IsCancellationRequested && !_updateApplied)
        {
            try
            {
                await Task.Delay(InstalledFilesInterval, shutdownToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }

            // Once this app has swapped its own folders for an update, the files are meant to differ.
            if (_updateApplied)
            {
                break;
            }

            await CheckInstalledFilesAsync();
        }
    }

    /// <summary>
    /// Compares the files on disk with how they were at start-up and, when they differ, says so in the log and tells the
    /// website (with the next running report), once per change. See <see cref="InstalledFiles"/> for why this matters.
    /// </summary>
    internal async Task CheckInstalledFilesAsync()
    {
        try
        {
            string? replaced = InstalledFiles.ReplacedWith(_installAtStart, InstalledFiles.Read(_installFolder));
            if (replaced == _filesReplacedDiskVersion)
            {
                return;
            }

            _filesReplacedDiskVersion = replaced;

            // Report first, then log: in a process whose files were overwritten the logger itself can fail (seen
            // 2026-12-03: "An error occurred while writing to logger(s)"), and the website must hear of it regardless.
            await ReportRunningStatusAsync();

            TryLog(() =>
            {
                if (replaced == null)
                {
                    _logger.LogInformation("The files this app runs from are as they were at start-up again");
                }
                else
                {
                    _logger.LogWarning(
                        "The files this app runs from were replaced while it was running (version now on disk: {DiskVersion}, running: {Current}). A running .NET process cannot be relied on after that: restart the add-on",
                        replaced, _currentVersion ?? "unknown");
                }
            });
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogWarning(ex, "Could not check whether the files this app runs from were replaced"));
        }
    }

    /// <summary>Runs a logging call, ignoring a failure of the logger itself (see <see cref="CheckInstalledFilesAsync"/>).</summary>
    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
            // Nothing else to tell: the logger is what failed.
        }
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

            await _apiClient.ReportRunningVersionAsync(_configuration.HouseId, _currentVersion!, addon, _filesReplacedDiskVersion);

            // Logging comes after the report, and a failing logger must not turn a sent report into an error.
            TryLog(() =>
            {
                if (addon?.Watchdog == false && !_warnedWatchdogOff)
                {
                    _warnedWatchdogOff = true;
                    _logger.LogWarning("This add-on's watchdog is off: Home Assistant will not restart the app if it stops");
                }

                _logger.LogInformation("Reported running version {Version} (add-on watchdog: {Watchdog}, boot: {Boot})",
                    _currentVersion, addon?.Watchdog?.ToString() ?? "unknown", addon?.Boot ?? "unknown");
            });
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogWarning(ex, "Failed to report running version"));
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

    /// <summary>
    /// True when <paramref name="desired"/> is an older build than <paramref name="current"/>. Versions are build times
    /// (yyyyMMddHHmmss), so they compare as text; anything else is never "older" and is left to the old behaviour.
    /// </summary>
    internal static bool IsOlderBuild(string desired, string? current) =>
        current != null && IsBuildStamp(desired) && IsBuildStamp(current) && string.CompareOrdinal(desired, current) < 0;

    private static bool IsBuildStamp(string version) => version.Length == 14 && System.Linq.Enumerable.All(version, char.IsAsciiDigit);

    internal async Task CheckAndApplyUpdateAsync(bool fromSignal = false)
    {
        if (string.IsNullOrEmpty(_configuration.HouseId) || _updateApplied)
            return;

        if (!fromSignal && _time.GetUtcNow() < _noPollBefore)
        {
            _logger.LogDebug("Not polling for an update until {Until:u}: the last attempt failed", _noPollBefore);
            return;
        }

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

            // A desired version left behind by an earlier update (a deploy by copying files does not clear it) must not pull the
            // app back to an older build: that happened at 08:35 on 2026-12-03. Clear it and carry on; to go back, upload and
            // ask for a build with a newer stamp.
            if (IsOlderBuild(desiredVersion, _currentVersion))
            {
                _logger.LogWarning(
                    "The desired version {Desired} is older than the running {Current}: not going back, clearing it",
                    desiredVersion, _currentVersion);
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

    /// <summary>
    /// Tells the website how far the update has got. Best effort and capped at a few seconds: an update must never be held
    /// up, or fail, because the website could not be told.
    /// </summary>
    private async Task ReportProgressAsync(string version, string stage, string? detail = null)
    {
        try
        {
            Task report = _apiClient.ReportUpdateProgressAsync(_configuration.HouseId, version, stage, detail);
            Task finished = await Task.WhenAny(report, Task.Delay(ProgressReportTimeout));
            if (finished == report)
            {
                await report;
            }
            else
            {
                _logger.LogDebug("Reporting update stage {Stage} took more than {Seconds} s; carrying on", stage, ProgressReportTimeout.TotalSeconds);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not report update stage {Stage}", stage);
        }
    }

    /// <summary>One failed attempt: tell the website why, and hold the poll off for longer each time it fails in a row.</summary>
    private async Task FailUpdateAsync(string version, string reason)
    {
        int index = Math.Min(_failedAttempts, FailureBackoff.Length - 1);
        _failedAttempts++;
        _noPollBefore = _time.GetUtcNow() + FailureBackoff[index];
        await ReportProgressAsync(version, AppUpdateStages.Failed, reason);
    }

    private async Task TryApplyUpdateAsync(string version)
    {
        if (!await _updateLock.WaitAsync(0))
        {
            _logger.LogInformation("Update already in progress, skipping");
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
                await FailUpdateAsync(version, $"Version {version} was already applied at {appliedAt:HH:mm} UTC but the app running now reports {_currentVersion ?? "no version"}; the build's version.txt may not match its upload");
                return;
            }

            _logger.LogInformation("Starting update to version {Version}", version);
            await ReportProgressAsync(version, AppUpdateStages.Received);

            // Get download URL
            string? downloadUrl = await _apiClient.GetDownloadUrlAsync(version);
            if (string.IsNullOrEmpty(downloadUrl))
            {
                _logger.LogError("Failed to get download URL for version {Version}", version);
                await FailUpdateAsync(version, $"No download link for version {version}: has it been uploaded?");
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
            await ReportProgressAsync(version, AppUpdateStages.Downloading);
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
            await ReportProgressAsync(version, AppUpdateStages.Applying);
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

            // From here the folder on disk is meant to differ from what this process started from.
            _updateApplied = true;
            _failedAttempts = 0;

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
            await ReportProgressAsync(version, AppUpdateStages.Restarting);
            await _shutdownService.RequestShutdownAsync($"Update applied: {version}", async () =>
            {
                AddonRestartOutcome outcome = await _restarter.RequestRestartAsync();
                _logger.LogInformation("Restart after update: {Outcome}; stopping the app now", outcome);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply update to version {Version}", version);

            // Say why on the website; a BadImageFormatException is the files-replaced case and its own message is no use.
            string reason = _filesReplacedDiskVersion != null
                ? $"The files this app runs from were replaced while it was running, so it cannot be trusted to update itself ({ex.GetType().Name}). Restart the add-on"
                : $"{ex.GetType().Name}: {ex.Message}";
            await FailUpdateAsync(version, reason);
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
