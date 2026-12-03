using HomeAssistant.Functions.Services;
using HomeAssistant.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace HomeAssistant.Functions;

public class AppReleaseFunctions
{
    private readonly ILogger<AppReleaseFunctions> _logger;
    private readonly AppReleaseStorageService _storageService;
    private readonly SignalRService _signalRService;

    public AppReleaseFunctions(
        ILogger<AppReleaseFunctions> logger,
        AppReleaseStorageService storageService,
        SignalRService signalRService)
    {
        _logger = logger;
        _storageService = storageService;
        _signalRService = signalRService;
    }

    [Function("GetLatestAppVersion")]
    public async Task<IActionResult> GetLatestAppVersion(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "app-release/latest")] HttpRequest req)
    {
        try
        {
            string? version = await _storageService.GetLatestVersionAsync();
            return new OkObjectResult(new { version });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting latest app version");
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    [Function("GetDesiredAppVersion")]
    public async Task<IActionResult> GetDesiredAppVersion(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "app-release/desired")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) ||
            string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            string? version = await _storageService.GetDesiredVersionAsync(houseIdStr.ToString());
            return new OkObjectResult(new { version });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting desired app version for house {HouseId}", houseIdStr.ToString());
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    [Function("SetDesiredAppVersion")]
    public async Task<IActionResult> SetDesiredAppVersion(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "app-release/desired")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) ||
            string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        if (!req.Query.TryGetValue("version", out StringValues versionStr) ||
            string.IsNullOrWhiteSpace(versionStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing version query parameter" });
        }

        string houseId = houseIdStr.ToString();
        string version = versionStr.ToString();

        try
        {
            DateTimeOffset requestedAt = DateTimeOffset.UtcNow;
            await _storageService.SetDesiredVersionAsync(houseId, version);
            await _storageService.BeginUpdateAsync(houseId, version, requestedAt);
            _logger.LogInformation("Set desired app version {Version} for house {HouseId}", version, houseId);

            // The send never throws, but says whether the messaging service took the message. The house app also polls, so
            // a failed or lost signal costs minutes, not the update: the page is told so, never "sent" when it was not.
            (bool signalSent, string? signalError) = await _signalRService.TrySendMessageToGroupAsync($"house-{houseId}", "update-available", new { version });
            if (!signalSent)
            {
                _logger.LogError("The update-available signal for house {HouseId} was not sent: {Error}", houseId, signalError);
            }

            try
            {
                await _storageService.RecordSignalOutcomeAsync(houseId, version, signalSent, signalError);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not record the update-available signal's outcome for house {HouseId}", houseId);
            }

            return new OkObjectResult(new { success = true, version, requestedAt, signalSent });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting desired app version for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    [Function("GetAppReleaseDownloadUrl")]
    public IActionResult GetAppReleaseDownloadUrl(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "app-release/download")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("version", out StringValues versionStr) ||
            string.IsNullOrWhiteSpace(versionStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing version query parameter" });
        }

        try
        {
            string url = _storageService.GenerateDownloadSasUrl(versionStr.ToString());
            return new OkObjectResult(new { url });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating download URL for version {Version}", versionStr.ToString());
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    [Function("UploadAppRelease")]
    public async Task<IActionResult> UploadAppRelease(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "app-release/upload")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("version", out StringValues versionStr) ||
            string.IsNullOrWhiteSpace(versionStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing version query parameter" });
        }

        string version = versionStr.ToString();

        try
        {
            await _storageService.UploadReleaseAsync(version, req.Body);
            await _storageService.SetLatestVersionAsync(version);

            _logger.LogInformation("Uploaded app release version {Version}", version);
            return new OkObjectResult(new { success = true, version });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error uploading app release version {Version}", version);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    [Function("GetRunningAppVersion")]
    public async Task<IActionResult> GetRunningAppVersion(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "app-release/running")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) ||
            string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            AppReleaseStorageService.RunningAppState state = await _storageService.GetRunningVersionAsync(houseIdStr.ToString());
            return new OkObjectResult(new
            {
                version = state.Version,
                reportedAt = state.ReportedAt,
                watchdog = state.Watchdog,
                boot = state.Boot,
                filesReplaced = state.FilesReplaced,
                diskVersion = state.DiskVersion
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting running app version for house {HouseId}", houseIdStr.ToString());
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    [Function("SetRunningAppVersion")]
    public async Task<IActionResult> SetRunningAppVersion(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "app-release/running")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) ||
            string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        if (!req.Query.TryGetValue("version", out StringValues versionStr) ||
            string.IsNullOrWhiteSpace(versionStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing version query parameter" });
        }

        string houseId = houseIdStr.ToString();
        string version = versionStr.ToString();

        // Optional, sent by newer apps: the add-on's watchdog and boot settings from the Supervisor. Anything missing
        // or unreadable is stored as "not reported", never guessed.
        bool? watchdog = req.Query.TryGetValue("watchdog", out StringValues watchdogStr) && bool.TryParse(watchdogStr.ToString(), out bool watchdogValue)
            ? watchdogValue
            : null;
        string? boot = req.Query.TryGetValue("boot", out StringValues bootStr) && IsKnownBootMode(bootStr.ToString())
            ? bootStr.ToString().ToLowerInvariant()
            : null;

        // Optional, sent by an app that noticed the files it runs from were replaced under it (a deploy that copies over
        // the running add-on). "unknown" means it could not read the version now on disk.
        string? filesReplacedStr = req.Query.TryGetValue("filesReplaced", out StringValues replacedValues) ? replacedValues.ToString() : null;
        bool filesReplaced = !string.IsNullOrWhiteSpace(filesReplacedStr);
        string? diskVersion = filesReplaced && !filesReplacedStr!.Equals("unknown", StringComparison.OrdinalIgnoreCase) && filesReplacedStr.Length <= 40
            ? filesReplacedStr
            : null;

        try
        {
            await _storageService.SetRunningVersionAsync(houseId, version, watchdog, boot, filesReplaced ? true : null, diskVersion);
            _logger.LogInformation("House {HouseId} reported running version {Version} (watchdog {Watchdog}, boot {Boot}, files replaced {FilesReplaced})",
                houseId, version, watchdog?.ToString() ?? "not reported", boot ?? "not reported", filesReplaced);

            // A report of exactly the version that was asked for is the update finished.
            try
            {
                AppReleaseStorageService.AppUpdateRecord? finished = await _storageService.MarkUpdateRunningAsync(houseId, version, DateTimeOffset.UtcNow);
                if (finished != null)
                {
                    await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "update-progress",
                        new { version, stage = finished.Stage, stageAt = finished.StageAt, detail = (string?)null });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not mark the update to {Version} as running for house {HouseId}", version, houseId);
            }

            try
            {
                await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "version-report",
                    new { version, watchdog, boot, filesReplaced = filesReplaced ? (bool?)true : null, diskVersion });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send SignalR version-report message to house {HouseId}", houseId);
            }

            return new OkObjectResult(new { success = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting running app version for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    private static bool IsKnownBootMode(string boot) =>
        boot.Equals("auto", StringComparison.OrdinalIgnoreCase) || boot.Equals("manual", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The house app says how far it has got with the update it was asked for (received, downloading, applying, restarting,
    /// or failed with a reason). Anonymous like the app's other reports: the app holds no function key.
    /// </summary>
    [Function("ReportAppUpdateProgress")]
    public async Task<IActionResult> ReportAppUpdateProgress(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "app-release/progress")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) || string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        if (!req.Query.TryGetValue("version", out StringValues versionStr) || string.IsNullOrWhiteSpace(versionStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing version query parameter" });
        }

        string stage = req.Query.TryGetValue("stage", out StringValues stageStr) ? stageStr.ToString() : string.Empty;
        if (!AppUpdateStages.IsAppReported(stage))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing stage query parameter" });
        }

        string? detail = req.Query.TryGetValue("detail", out StringValues detailStr) && !string.IsNullOrWhiteSpace(detailStr)
            ? detailStr.ToString()
            : null;
        if (detail != null && detail.Length > 300)
        {
            detail = detail[..300];
        }

        string houseId = houseIdStr.ToString();
        string version = versionStr.ToString();

        try
        {
            AppReleaseStorageService.AppUpdateRecord? updated = await _storageService.RecordUpdateProgressAsync(
                houseId, version, stage, detail, DateTimeOffset.UtcNow);

            if (updated == null)
            {
                // Not the update the website asked for (the app also applies updates set by hand), or already finished.
                return new OkObjectResult(new { success = true, recorded = false });
            }

            _logger.LogInformation("House {HouseId} reports update to {Version}: {Stage}{Detail}",
                houseId, version, stage, detail == null ? string.Empty : " (" + detail + ")");

            await _signalRService.SendMessageToGroupAsync($"house-{houseId}", "update-progress",
                new { version, stage = updated.Stage, stageAt = updated.StageAt, detail = updated.Detail });

            return new OkObjectResult(new { success = true, recorded = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error recording update progress for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// Everything the settings menu needs to say how an update is going, in one answer, with the server's clock so the
    /// page can judge "no answer yet" without trusting the browser's: the latest release, what is desired, what the house
    /// app last reported running, and the record of the last request.
    /// </summary>
    [Function("GetAppUpdateStatus")]
    public async Task<IActionResult> GetAppUpdateStatus(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "app-release/update-status")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) || string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        string houseId = houseIdStr.ToString();

        try
        {
            string? latest = await _storageService.GetLatestVersionAsync();
            string? desired = await _storageService.GetDesiredVersionAsync(houseId);
            AppReleaseStorageService.RunningAppState running = await _storageService.GetRunningVersionAsync(houseId);
            AppReleaseStorageService.AppUpdateRecord? update = await _storageService.GetUpdateAsync(houseId);

            return new OkObjectResult(new
            {
                serverTime = DateTimeOffset.UtcNow,
                latest,
                desired,
                running = new
                {
                    version = running.Version,
                    reportedAt = running.ReportedAt,
                    watchdog = running.Watchdog,
                    boot = running.Boot,
                    filesReplaced = running.FilesReplaced,
                    diskVersion = running.DiskVersion
                },
                update = update == null
                    ? null
                    : new
                    {
                        version = update.Version,
                        requestedAt = update.RequestedAt,
                        signalSent = update.SignalSent,
                        signalError = update.SignalError,
                        stage = update.Stage,
                        stageAt = update.StageAt,
                        detail = update.Detail
                    }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting update status for house {HouseId}", houseId);
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }

    [Function("AcknowledgeAppUpdate")]
    public async Task<IActionResult> AcknowledgeAppUpdate(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "app-release/acknowledge")] HttpRequest req)
    {
        if (!req.Query.TryGetValue("houseId", out StringValues houseIdStr) ||
            string.IsNullOrWhiteSpace(houseIdStr))
        {
            return new BadRequestObjectResult(new { error = "Invalid or missing houseId query parameter" });
        }

        try
        {
            await _storageService.ClearDesiredVersionAsync(houseIdStr.ToString());
            _logger.LogInformation("House {HouseId} acknowledged update", houseIdStr.ToString());
            return new OkObjectResult(new { success = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error acknowledging update for house {HouseId}", houseIdStr.ToString());
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }
    }
}
