using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy;

internal class EnergyHistoryPushService
{
    private readonly HistoryService _historyService;
    private readonly IEnergyRateHistoryReader _rateHistory;
    private readonly IDeviceSettingsPersistenceService _deviceSettings;
    private readonly IEnergyHistoryApiClient _apiClient;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EnergyHistoryPushService> _logger;
    private readonly IGracefulShutdownService _shutdownService;
    private readonly IVppEventSource _vppEvents;
    private readonly Notifications.IVppHourLedger? _vppHours;

    public EnergyHistoryPushService(
        HistoryService historyService,
        IEnergyRateHistoryReader rateHistory,
        IDeviceSettingsPersistenceService deviceSettings,
        IEnergyHistoryApiClient apiClient,
        WebSynchronisationConfiguration configuration,
        TimeProvider timeProvider,
        ILogger<EnergyHistoryPushService> logger,
        IGracefulShutdownService shutdownService,
        IVppEventSource vppEvents,
        Notifications.IVppHourLedger? vppHours = null)
    {
        _vppEvents = vppEvents;
        _vppHours = vppHours;
        _historyService = historyService;
        _rateHistory = rateHistory;
        _deviceSettings = deviceSettings;
        _apiClient = apiClient;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _logger = logger;
        _shutdownService = shutdownService;
    }

    public void Initialize()
    {
        _ = RunHourlyPushAsync();
    }

    private async Task RunHourlyPushAsync()
    {
        CancellationToken shutdownToken = _shutdownService.ShutdownToken;

        // Wait for initial startup
        try { await Task.Delay(TimeSpan.FromSeconds(15), shutdownToken); }
        catch (TaskCanceledException) { return; }

        while (!shutdownToken.IsCancellationRequested)
        {
            try
            {
                // Calculate delay until next hour boundary + 2 minutes (to let sensors settle)
                DateTime localNow = _timeProvider.GetLocalNow().DateTime;
                DateTime nextHour = new DateTime(localNow.Year, localNow.Month, localNow.Day, localNow.Hour, 0, 0)
                    .AddHours(1)
                    .AddMinutes(2);
                TimeSpan delay = nextHour - localNow;

                if (delay > TimeSpan.Zero)
                {
                    try { await Task.Delay(delay, shutdownToken); }
                    catch (TaskCanceledException) { break; }
                }

                // Push the previous hour's data
                DateTime now = _timeProvider.GetLocalNow().DateTime;
                int previousHour = now.Hour == 0 ? 23 : now.Hour - 1;
                DateTime targetDate = now.Hour == 0 ? now.AddDays(-1) : now;
                string date = targetDate.ToString("yyyy-MM-dd");

                await PushHourAsync(date, previousHour);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in energy history push loop, will retry next hour");
                try { await Task.Delay(TimeSpan.FromMinutes(5), shutdownToken); }
                catch (TaskCanceledException) { break; }
            }
        }

        _logger.LogInformation("Energy history push service stopped due to shutdown");
    }

    private async Task PushHourAsync(string date, int hour)
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            _logger.LogWarning("Cannot push energy history - HouseId not configured");
            return;
        }

        DeviceSettingsDto settings = await _deviceSettings.GetSettingsAsync();
        RealtimePowerSettingsDto? power = settings.RealtimePower;

        if (power == null)
        {
            _logger.LogWarning("Cannot push energy history - RealtimePower settings not configured");
            return;
        }

        string? solarId = power.SolarPowerSensorId;
        string? batteryId = power.BatteryPowerSensorId;
        string? gridImportId = power.GridImportPowerSensorId;
        string? gridExportId = power.GridExportPowerSensorId;

        if (string.IsNullOrEmpty(solarId) || string.IsNullOrEmpty(batteryId) ||
            string.IsNullOrEmpty(gridImportId) || string.IsNullOrEmpty(gridExportId))
        {
            _logger.LogWarning("Cannot push energy history - not all power sensor IDs configured");
            return;
        }

        BatterySettingsDto? battery = settings.Battery;
        string? importRateId = battery?.ElectricityRateSensorId;
        string? exportRateId = battery?.ExportRateSensorId;

        TimeZoneInfo localTimeZone = _timeProvider.LocalTimeZone;
        DateOnly localDate = DateOnly.Parse(date);
        DateTime hourStart = localDate.ToDateTime(new TimeOnly(hour, 0));
        DateTime hourEnd = hourStart.AddHours(1);

        DateTime fromUtc = TimeZoneInfo.ConvertTimeToUtc(hourStart, localTimeZone);
        DateTime toUtc = TimeZoneInfo.ConvertTimeToUtc(hourEnd, localTimeZone);

        try
        {
            Task<IReadOnlyList<NumericHistoryEntry>> solarTask = _historyService.GetEntityNumericHistory(solarId, fromUtc, toUtc);
            Task<IReadOnlyList<NumericHistoryEntry>> batteryTask = _historyService.GetEntityNumericHistory(batteryId, fromUtc, toUtc);
            Task<IReadOnlyList<NumericHistoryEntry>> gridImportTask = _historyService.GetEntityNumericHistory(gridImportId, fromUtc, toUtc);
            Task<IReadOnlyList<NumericHistoryEntry>> gridExportTask = _historyService.GetEntityNumericHistory(gridExportId, fromUtc, toUtc);

            // The rates come from the sensors' history, with any stretch the sensor was unavailable filled in from
            // Octopus. Reading them as numbers would turn "unavailable" into 0p/kWh (HOME-ASSISTANT.md gotcha 36).
            Task<EnergyRateHistory>? importRateTask = !string.IsNullOrEmpty(importRateId)
                ? _rateHistory.GetAsync(importRateId, isExport: false, fromUtc, toUtc)
                : null;
            Task<EnergyRateHistory>? exportRateTask = !string.IsNullOrEmpty(exportRateId)
                ? _rateHistory.GetAsync(exportRateId, isExport: true, fromUtc, toUtc)
                : null;

            List<Task> allTasks = [solarTask, batteryTask, gridImportTask, gridExportTask];
            if (importRateTask != null) allTasks.Add(importRateTask);
            if (exportRateTask != null) allTasks.Add(exportRateTask);
            await Task.WhenAll(allTasks);

            double solarKwh = IntegrateToKwh(await solarTask, fromUtc, toUtc);
            double batteryKwh = IntegrateToKwh(await batteryTask, fromUtc, toUtc);
            double gridImportKwh = IntegrateToKwh(await gridImportTask, fromUtc, toUtc);
            double gridExportKwh = IntegrateToKwh(await gridExportTask, fromUtc, toUtc);

            double gridKwh = gridImportKwh - gridExportKwh;
            double houseKwh = Math.Max(0, solarKwh + gridKwh - batteryKwh);

            EnergyRateHistory? importRates = importRateTask != null ? await importRateTask : null;
            EnergyRateHistory? exportRates = exportRateTask != null ? await exportRateTask : null;

            // No rate anywhere for energy that moved: leave the hour out rather than store a cost of 0p. A later
            // backfill of the day (on startup, or asked for by the web app) writes it once rates can be found.
            if (HasUnpricedEnergy(importRates, gridImportKwh, fromUtc, toUtc) ||
                HasUnpricedEnergy(exportRates, gridExportKwh, fromUtc, toUtc))
            {
                _logger.LogWarning(
                    "Not pushing energy hour {Hour} for {Date}: there is no import or export rate for part of it, neither from " +
                    "Home Assistant nor from Octopus, so its cost cannot be worked out. A backfill of the day will add it",
                    hour, date);
                return;
            }

            // Calculate costs by integrating power × rate over the hour
            double importCostPence = 0;
            double exportCostPence = 0;
            if (importRates != null)
            {
                importCostPence = IntegrateCostPence(await gridImportTask, importRates.Entries, fromUtc, toUtc);
            }
            if (exportRates != null)
            {
                exportCostPence = IntegrateCostPence(await gridExportTask, exportRates.Entries, fromUtc, toUtc);
            }

            double vppExportKwh = VppNetExportKwh(await gridExportTask, await gridImportTask,
                _vppEvents.EventsBetween(fromUtc, toUtc), fromUtc, toUtc);
            double vppEarningsPence = vppExportKwh * VppPencePerKwh;

            await _apiClient.PostEnergyHourAsync(_configuration.HouseId, date, hour, gridKwh, batteryKwh, solarKwh, houseKwh, importCostPence, exportCostPence,
                Math.Round(vppExportKwh, 4), Math.Round(vppEarningsPence, 2));
            _vppHours?.Record(new DateTimeOffset(fromUtc, TimeSpan.Zero), vppExportKwh, vppEarningsPence);

            _logger.LogInformation(
                "Pushed energy hour {Hour} for {Date}: solar={Solar:F3} battery={Battery:F3} grid={Grid:F3} house={House:F3} kWh, importCost={ImportCost:F2}p exportCost={ExportCost:F2}p vpp={VppEarnings:F2}p",
                hour, date, solarKwh, batteryKwh, gridKwh, houseKwh, importCostPence, exportCostPence, vppEarningsPence);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error pushing energy history for hour {Hour} on {Date}", hour, date);
        }
    }

    /// <summary>What Axle pays per kWh exported during an export event (axle.energy, read 2026-11-26).</summary>
    internal const double VppPencePerKwh = 100;

    /// <summary>
    /// Net kWh exported during Axle export events (not opted out) within [fromUtc, toUtc): for each event, export minus
    /// import over the part of it inside the window, never below zero. Axle pays on the smart meter's net export over
    /// the event (FoxESS forum reports, 2026), so energy imported in the window counts against it. An estimate: the
    /// inverter's readings, not the meter's.
    /// </summary>
    internal static double VppNetExportKwh(IReadOnlyList<NumericHistoryEntry> gridExport, IReadOnlyList<NumericHistoryEntry> gridImport,
        IReadOnlyList<VppEvent> events, DateTime fromUtc, DateTime toUtc)
    {
        double total = 0;
        foreach (VppEvent vppEvent in events)
        {
            if (vppEvent.Direction != VppEventDirection.Export || vppEvent.OptedOut)
            {
                continue;
            }

            DateTime from = vppEvent.Start.UtcDateTime > fromUtc ? vppEvent.Start.UtcDateTime : fromUtc;
            DateTime to = vppEvent.End.UtcDateTime < toUtc ? vppEvent.End.UtcDateTime : toUtc;
            if (to <= from)
            {
                continue;
            }

            total += Math.Max(0, IntegrateToKwh(gridExport, from, to) - IntegrateToKwh(gridImport, from, to));
        }

        return total;
    }

    /// <summary>
    /// True when energy moved in the window (more than a watt-hour) over a stretch for which no rate could be found.
    /// An hour with nothing flowing needs no rate, so a missing one there does not matter.
    /// </summary>
    internal static bool HasUnpricedEnergy(EnergyRateHistory? rates, double kwh, DateTime fromUtc, DateTime toUtc) =>
        rates != null && Math.Abs(kwh) > 0.001 && !rates.IsPricedThroughout(fromUtc, toUtc);

    /// <summary>
    /// Integrates power readings (watts) over a time window to produce energy (kWh).
    /// Uses trapezoidal integration between state-change entries.
    /// </summary>
    internal static double IntegrateToKwh(IReadOnlyList<NumericHistoryEntry> entries, DateTime fromUtc, DateTime toUtc)
    {
        if (entries.Count == 0)
            return 0;

        double totalWattSeconds = 0;

        for (int i = 0; i < entries.Count; i++)
        {
            DateTime entryTime = entries[i].LastChanged.ToUniversalTime();
            double watts = entries[i].State;

            // Clamp entry time to the window
            DateTime segmentStart = entryTime < fromUtc ? fromUtc : entryTime;

            // Segment ends at next entry or end of window
            DateTime segmentEnd;
            if (i + 1 < entries.Count)
            {
                DateTime nextTime = entries[i + 1].LastChanged.ToUniversalTime();
                segmentEnd = nextTime > toUtc ? toUtc : nextTime;
            }
            else
            {
                segmentEnd = toUtc;
            }

            if (segmentEnd > segmentStart)
            {
                double seconds = (segmentEnd - segmentStart).TotalSeconds;
                totalWattSeconds += watts * seconds;
            }
        }

        // Convert watt-seconds to kWh
        return totalWattSeconds / 3_600_000.0;
    }

    /// <summary>
    /// Integrates power (watts) × rate (£/kWh) over a time window to produce cost in pence.
    /// Splits power segments at rate change boundaries so mid-hour price changes are handled correctly.
    /// </summary>
    internal static double IntegrateCostPence(
        IReadOnlyList<NumericHistoryEntry> powerEntries,
        IReadOnlyList<NumericHistoryEntry> rateEntries,
        DateTime fromUtc,
        DateTime toUtc)
    {
        if (powerEntries.Count == 0 || rateEntries.Count == 0)
            return 0;

        // Build sorted list of rate change timestamps and values within [from, to]
        List<(DateTime Time, double RatePoundsPerKwh)> rateTimeline = [];
        for (int i = 0; i < rateEntries.Count; i++)
        {
            DateTime t = rateEntries[i].LastChanged.ToUniversalTime();
            DateTime clamped = t < fromUtc ? fromUtc : t;
            if (clamped >= toUtc) continue;
            rateTimeline.Add((clamped, rateEntries[i].State));
        }

        if (rateTimeline.Count == 0)
            return 0;

        double totalCostPence = 0;

        for (int i = 0; i < powerEntries.Count; i++)
        {
            DateTime entryTime = powerEntries[i].LastChanged.ToUniversalTime();
            double watts = powerEntries[i].State;

            DateTime segmentStart = entryTime < fromUtc ? fromUtc : entryTime;
            DateTime segmentEnd;
            if (i + 1 < powerEntries.Count)
            {
                DateTime nextTime = powerEntries[i + 1].LastChanged.ToUniversalTime();
                segmentEnd = nextTime > toUtc ? toUtc : nextTime;
            }
            else
            {
                segmentEnd = toUtc;
            }

            if (segmentEnd <= segmentStart)
                continue;

            // Split this power segment at rate change boundaries
            DateTime subStart = segmentStart;
            while (subStart < segmentEnd)
            {
                // Find the rate applicable at subStart
                double ratePoundsPerKwh = rateTimeline[0].RatePoundsPerKwh;
                DateTime nextRateChange = segmentEnd;

                for (int r = 0; r < rateTimeline.Count; r++)
                {
                    if (rateTimeline[r].Time <= subStart)
                    {
                        ratePoundsPerKwh = rateTimeline[r].RatePoundsPerKwh;
                    }
                    else
                    {
                        // This is the next rate change after subStart
                        nextRateChange = rateTimeline[r].Time < segmentEnd ? rateTimeline[r].Time : segmentEnd;
                        break;
                    }
                }

                DateTime subEnd = nextRateChange < segmentEnd ? nextRateChange : segmentEnd;
                double seconds = (subEnd - subStart).TotalSeconds;

                // cost_pence = watts × (£/kWh × 100) × seconds / 3,600,000
                totalCostPence += watts * (ratePoundsPerKwh * 100.0) * seconds / 3_600_000.0;

                subStart = subEnd;
            }
        }

        return totalCostPence;
    }
}
