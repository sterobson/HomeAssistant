using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Shared;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy;

internal class ElectricityRatePushService
{
    private readonly IScheduler _scheduler;
    private readonly IElectricityRatesReader _ratesReader;
    private readonly IElectricityMeter _electricityMeter;
    private readonly IBatteryPricingApiClient _pricingApiClient;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly HistoryService _historyService;
    private readonly IDeviceSettingsPersistenceService _settingsPersistence;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ElectricityRatePushService> _logger;
    private readonly IGracefulShutdownService _shutdownService;
    private readonly IEnergyRateHistoryReader _rateHistoryReader;

    public ElectricityRatePushService(
        IScheduler scheduler,
        IElectricityRatesReader ratesReader,
        IElectricityMeter electricityMeter,
        IBatteryPricingApiClient pricingApiClient,
        WebSynchronisationConfiguration configuration,
        HistoryService historyService,
        IDeviceSettingsPersistenceService settingsPersistence,
        TimeProvider timeProvider,
        ILogger<ElectricityRatePushService> logger,
        IGracefulShutdownService shutdownService,
        IEnergyRateHistoryReader rateHistoryReader)
    {
        _rateHistoryReader = rateHistoryReader;
        _scheduler = scheduler;
        _ratesReader = ratesReader;
        _electricityMeter = electricityMeter;
        _pricingApiClient = pricingApiClient;
        _configuration = configuration;
        _historyService = historyService;
        _settingsPersistence = settingsPersistence;
        _timeProvider = timeProvider;
        _logger = logger;
        _shutdownService = shutdownService;
    }

    public void Initialize()
    {
        // Initial push after 30s delay
        Task.Delay(TimeSpan.FromSeconds(1)).ContinueWith(async _ =>
        {
            await PushScheduledPricingAsync();
        });

        // Re-push every hour
        _scheduler.SchedulePeriodic(TimeSpan.FromHours(1), async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            await PushScheduledPricingAsync();
        });

        // Subscribe to sensor rate changes
        _electricityMeter.OnCurrentRatePerKwhChanged(async change =>
        {
            await HandleRateChangeAsync(change.New);
        });
    }

    internal async Task PushScheduledPricingAsync()
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            _logger.LogWarning("Cannot push pricing - HouseId not configured");
            return;
        }

        try
        {
            DateTime now = _timeProvider.GetLocalNow().DateTime;
            DateTime end = now.AddHours(48);

            // Calculate dates covered by now → now+48h
            List<DateTime> dates = [];
            for (DateTime date = now.Date; date <= end.Date; date = date.AddDays(1))
            {
                dates.Add(date);
            }

            int pushed = 0;
            bool todayPushed = true;
            foreach (DateTime date in dates)
            {
                bool done = await PushPricingForDateAsync(date);
                if (done)
                {
                    pushed++;
                }
                else if (date == dates[0])
                {
                    todayPushed = false;
                }
            }

            _logger.LogInformation("Pushed pricing data for {Count} of {Total} dates", pushed, dates.Count);

            // Today has to be there (tomorrow's and the day after's often are not, yet), so when it was left out because a side was
            // missing the push is tried again soon, not at the next hour: the reader itself asks Octopus again after 5 minutes.
            if (!todayPushed)
            {
                ScheduleRetryOfToday();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during scheduled pricing push");
        }
    }

    /// <summary>How long after a push that had to leave today out the next one is tried (the reader retries a failed Octopus fetch after 5 minutes).</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    private int _retryPending;

    private void ScheduleRetryOfToday()
    {
        if (Interlocked.Exchange(ref _retryPending, 1) == 1)
        {
            return;
        }

        _ = Task.Delay(RetryDelay).ContinueWith(async _ =>
        {
            Interlocked.Exchange(ref _retryPending, 0);
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            await PushScheduledPricingAsync();
        });
    }

    /// <summary>Pushes one day's prices. False when there was nothing to push (a side has no rates), so the stored day is as it was.</summary>
    internal async Task<bool> PushPricingForDateAsync(DateTime date)
    {
        DateTime dayStart = date.Date;
        DateTime dayEnd = dayStart.AddDays(1);
        TimeZoneInfo localZone = TimeZoneInfo.Local;
        DateTime dayStartUtc = TimeZoneInfo.ConvertTimeToUtc(dayStart, localZone);
        DateTime dayEndUtc = TimeZoneInfo.ConvertTimeToUtc(dayEnd, localZone);

        List<EnergyRate> importRates = await _ratesReader.GetElectricityImportRatesAsync(dayStartUtc, dayEndUtc);
        List<EnergyRate> exportRates = await _ratesReader.GetElectricityExportRatesAsync(dayStartUtc, dayEndUtc);

        List<PricingSlot> apiSlots = PricingSlot.FromEnergyRatesExact(importRates, exportRates, date);

        // A day with no usable prices (a side not published yet, or one that failed to load) is not pushed: the page keeps
        // what it has, and the stored rows are never overwritten with a price of 0. On 2026-12-02 an export fetch that
        // failed at 20:59 UTC was pushed as 0p export at 21:29 and showed until the next push an hour later.
        if (apiSlots.Count == 0)
        {
            LogLevel level = date.Date <= _timeProvider.GetLocalNow().Date ? LogLevel.Warning : LogLevel.Information;
            _logger.Log(level,
                "Not pushing prices for {Date}: {Import} import and {Export} export rates are known, and a day needs both",
                date.ToString("yyyy-MM-dd"), importRates.Count, exportRates.Count);
            return false;
        }

        // Where Octopus has published only the start of the day (Flux: tomorrow only to 02:00), the rest follows the previous day's pattern, as
        // the battery planner prices it, so the page shows what the plan assumes instead of the last rate held flat (Kevin, 3 December 2026).
        (int? importFrom, int? exportFrom) = PricingSlot.UncoveredFrom(importRates, exportRates, date);
        if (importFrom != null || exportFrom != null)
        {
            DateTime previousStartUtc = TimeZoneInfo.ConvertTimeToUtc(dayStart.AddDays(-1), localZone);
            List<EnergyRate> previousImport = await _ratesReader.GetElectricityImportRatesAsync(previousStartUtc, dayStartUtc);
            List<EnergyRate> previousExport = await _ratesReader.GetElectricityExportRatesAsync(previousStartUtc, dayStartUtc);
            List<PricingSlot> previousSlots = PricingSlot.FromEnergyRatesExact(previousImport, previousExport, date.AddDays(-1));
            apiSlots = PricingSlot.CompleteFromPreviousDay(apiSlots, previousSlots, (importFrom, exportFrom));
        }

        // For today, merge sensor history (past/current) with API forecasts (future)
        DateTime now = _timeProvider.GetLocalNow().DateTime;
        List<PricingSlot> slots;
        if (date.Date == now.Date)
        {
            slots = await MergeSensorHistoryWithApiSlotsAsync(apiSlots, dayStart, dayStartUtc, now);
        }
        else
        {
            slots = apiSlots;
        }

        // The overrides are only in memory, so after a restart today has none, and this push would store the published rates alone
        // over this morning's dispatch prices (2026-12-02: the 15:18 restart wiped the 10:30 to 11:00 dip). The recorder still has
        // what the sensor did, so today's overrides are rebuilt from it before the first push of the day.
        if (date.Date == now.Date)
        {
            await RestoreOverridesFromSensorHistoryAsync(apiSlots, importRates, now, dayStartUtc, dayEndUtc);
        }

        // Every override the live sensor has put on this day, so the hourly push does not undo them: the published rates
        // know nothing of a smart-charge dispatch, and without this the cheap half hours vanished from the day's prices.
        List<AppliedOverride> dayOverrides = _overrides.Where(o => o.Date == date.Date).OrderBy(o => o.StartMinute).ToList();
        string dateStr = date.ToString("yyyy-MM-dd");
        if (dayOverrides.Count > 0)
        {
            // A dispatch is a one-off, so the page must not repeat it on the days past the rates it has: while tomorrow's rates are
            // not out, today is the last day it knows. It gets the published rates alongside, first, so the push below (whose
            // event redraws the page) finds them. A copy, since applying an override changes the slots in place. It is left in
            // place when the overrides end: it is Octopus's own rates, which are what the page wants either way.
            try
            {
                await _pricingApiClient.PostPublishedPricingAsync(_configuration.HouseId, dateStr, PricingSlot.CopyOf(slots));
            }
            catch (Exception ex)
            {
                // The day's real prices still go out below; the page then repeats them, override included, as before.
                _logger.LogWarning(ex, "Could not push the published rates for {Date}", dateStr);
            }
        }

        foreach (AppliedOverride applied in dayOverrides)
        {
            slots = BatteryControlService.ApplyRateOverride(slots, applied.StartMinute, applied.EndMinute, applied.Pence);
        }

        await _pricingApiClient.PostPricingAsync(_configuration.HouseId, dateStr, slots);

        _logger.LogDebug("Pushed {Count} pricing slots for {Date}", slots.Count, dateStr);
        return true;
    }

    /// <summary>
    /// Merges sensor history (for past/current time) with API forecast slots (for future).
    /// Discards API slots at or before current time and replaces them with slots built from
    /// HA sensor history at their actual change times.
    /// </summary>
    private async Task<List<PricingSlot>> MergeSensorHistoryWithApiSlotsAsync(
        List<PricingSlot> apiSlots, DateTime dayStart, DateTime dayStartUtc, DateTime now)
    {
        return [.. apiSlots];

        try
        {
            DeviceSettingsDto settings = await _settingsPersistence.GetSettingsAsync();
            string? importSensorId = settings.Battery?.ElectricityRateSensorId;
            string? exportSensorId = settings.Battery?.ExportRateSensorId;

            if (string.IsNullOrEmpty(importSensorId) && string.IsNullOrEmpty(exportSensorId))
            {
                _logger.LogDebug("No rate sensors configured, using API rates only");
                return apiSlots;
            }

            int currentMinute = now.Hour * 60 + now.Minute;

            // Query sensor history with 24h padding before dayStart for midnight boundary lookup
            DateTime paddedFromUtc = dayStartUtc.AddHours(-24);

            IReadOnlyList<NumericHistoryEntry> importHistory = [];
            IReadOnlyList<NumericHistoryEntry> exportHistory = [];

            if (!string.IsNullOrEmpty(importSensorId))
            {
                importHistory = await _historyService.GetEntityNumericHistory(importSensorId, paddedFromUtc, now);
            }

            if (!string.IsNullOrEmpty(exportSensorId))
            {
                exportHistory = await _historyService.GetEntityNumericHistory(exportSensorId, paddedFromUtc, now);
            }

            if (importHistory.Count == 0 && exportHistory.Count == 0)
            {
                _logger.LogDebug("No sensor history available, using API rates only");
                return apiSlots;
            }

            // Build sensor slots for past/current (midnight to now)
            List<PricingSlot> sensorSlots = BuildSensorSlotsForToday(
                importHistory, exportHistory, dayStart, dayStartUtc, TimeZoneInfo.Local, currentMinute);

            // Keep only API slots after current time
            List<PricingSlot> futureApiSlots = apiSlots
                .Where(s => s.TimeMinutes > currentMinute)
                .ToList();

            // Merge sensor slots (past/current) with API slots (future)
            List<PricingSlot> merged = [.. sensorSlots, .. futureApiSlots];
            merged.Sort((a, b) => a.TimeMinutes.CompareTo(b.TimeMinutes));

            _logger.LogInformation(
                "Merged pricing: {SensorCount} sensor slots (past/current) + {ApiCount} API slots (future) = {TotalCount} total",
                sensorSlots.Count, futureApiSlots.Count, merged.Count);

            return merged;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to merge sensor history, using API rates only");
            return apiSlots;
        }
    }

    /// <summary>
    /// Builds pricing slots from sensor history for today, from midnight up to currentMinute.
    /// Each slot is placed at the actual sensor change time, with rates converted from £/kWh to p/kWh.
    /// </summary>
    private static List<PricingSlot> BuildSensorSlotsForToday(
        IReadOnlyList<NumericHistoryEntry> importHistory,
        IReadOnlyList<NumericHistoryEntry> exportHistory,
        DateTime localMidnight,
        DateTime dayStartUtc,
        TimeZoneInfo localZone,
        int currentMinute)
    {
        List<NumericHistoryEntry> sortedImport = importHistory.OrderBy(e => e.LastChanged).ToList();
        List<NumericHistoryEntry> sortedExport = exportHistory.OrderBy(e => e.LastChanged).ToList();

        // Build a map of minute → (importRate, exportRate) from sensor change times
        SortedDictionary<int, (double? ImportRate, double? ExportRate)> rateChanges = new()
        {
            // Always seed minute 0 so midnight is present
            [0] = (null, null)
        };

        // Record import rate changes within today up to currentMinute
        foreach (NumericHistoryEntry entry in sortedImport)
        {
            DateTime entryUtc = entry.LastChanged.ToUniversalTime();
            if (entryUtc >= dayStartUtc)
            {
                DateTime entryLocal = TimeZoneInfo.ConvertTimeFromUtc(entryUtc, localZone);
                int minutes = (int)(entryLocal - localMidnight).TotalMinutes;
                if (minutes >= 0 && minutes <= currentMinute)
                {
                    rateChanges.TryGetValue(minutes, out (double? ImportRate, double? ExportRate) existing);
                    rateChanges[minutes] = (entry.State * 100, existing.ExportRate);
                }
            }
        }

        // Record export rate changes within today up to currentMinute
        foreach (NumericHistoryEntry entry in sortedExport)
        {
            DateTime entryUtc = entry.LastChanged.ToUniversalTime();
            if (entryUtc >= dayStartUtc)
            {
                DateTime entryLocal = TimeZoneInfo.ConvertTimeFromUtc(entryUtc, localZone);
                int minutes = (int)(entryLocal - localMidnight).TotalMinutes;
                if (minutes >= 0 && minutes <= currentMinute)
                {
                    rateChanges.TryGetValue(minutes, out (double? ImportRate, double? ExportRate) existing);
                    rateChanges[minutes] = (existing.ImportRate, entry.State * 100);
                }
            }
        }

        // Walk the timeline, carrying forward the most recent known rate.
        // Rates at midnight come from FindRateAtTime (using padded history).
        double currentImport = FindRateAtTime(sortedImport, dayStartUtc) * 100;
        double currentExport = FindRateAtTime(sortedExport, dayStartUtc) * 100;

        List<PricingSlot> slots = [];

        foreach (KeyValuePair<int, (double? ImportRate, double? ExportRate)> entry in rateChanges)
        {
            if (entry.Value.ImportRate.HasValue)
                currentImport = entry.Value.ImportRate.Value;
            if (entry.Value.ExportRate.HasValue)
                currentExport = entry.Value.ExportRate.Value;

            slots.Add(new PricingSlot
            {
                TimeMinutes = entry.Key,
                ImportPrice = Math.Round(currentImport, 5),
                ExportPrice = Math.Round(currentExport, 5)
            });
        }

        return slots;
    }

    /// <summary>
    /// Finds the rate that was active at a given UTC time by finding the most recent
    /// entry at or before the target time. Used for midnight boundary lookups.
    /// </summary>
    private static double FindRateAtTime(IReadOnlyList<NumericHistoryEntry> sortedHistory, DateTime targetUtc)
    {
        double rate = 0;
        bool found = false;
        foreach (NumericHistoryEntry entry in sortedHistory)
        {
            DateTime entryUtc = entry.LastChanged.ToUniversalTime();
            if (entryUtc <= targetUtc)
            {
                rate = entry.State;
                found = true;
            }
        }

        if (!found && sortedHistory.Count > 0)
        {
            rate = sortedHistory[0].State;
        }

        return rate;
    }

    /// <summary>A rate the live sensor switched to that differs from what Octopus published: this day, from minute, to minute (exclusive), at pence.</summary>
    private sealed class AppliedOverride
    {
        public DateTime Date { get; init; }
        public int StartMinute { get; init; }
        public int EndMinute { get; set; }
        public double Pence { get; init; }
    }

    private readonly List<AppliedOverride> _overrides = [];

    /// <summary>The day whose overrides have been rebuilt from the sensor's history in this run of the app.</summary>
    private DateTime? _overridesRestoredFor;

    /// <summary>A rate must differ from the published one by this much (p/kWh) to count as an override, as when the sensor changes.</summary>
    private const double OverrideTolerancePence = 0.1;

    /// <summary>
    /// Rebuilds today's overrides from the import-rate sensor's history, once per day per run of the app. Overrides the app
    /// already holds are kept as they are (they know where a dispatch really ends); the rebuilt ones fill the minutes they do
    /// not cover. Any failure leaves things as they were and is tried again at the next push, so a recorder that is not
    /// reachable in the first seconds after a start only delays it.
    /// </summary>
    private async Task RestoreOverridesFromSensorHistoryAsync(
        List<PricingSlot> publishedSlots, List<EnergyRate> publishedImportRates, DateTime now, DateTime dayStartUtc, DateTime dayEndUtc)
    {
        if (_overridesRestoredFor == now.Date)
        {
            return;
        }

        try
        {
            DeviceSettingsDto settings = await _settingsPersistence.GetSettingsAsync();
            string? sensorId = settings?.Battery?.ElectricityRateSensorId;
            DateTime nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            if (string.IsNullOrEmpty(sensorId) || nowUtc <= dayStartUtc)
            {
                return;
            }

            EnergyRateHistory? history = await _rateHistoryReader.GetAsync(sensorId, false, dayStartUtc, nowUtc);
            if (history == null)
            {
                return;
            }

            int currentMinute = now.Hour * 60 + now.Minute;
            List<(int Start, int End, double Pence)> runs = OverrideRunsFromSensorHistory(history.Entries, publishedSlots, now.Date, currentMinute);

            // A run that reaches now is a dispatch still going: it ends where Home Assistant's half hours say, as for a live change.
            if (runs.Count > 0 && runs[^1].End == currentMinute + 1)
            {
                (int Start, int End, double Pence) active = runs[^1];
                List<EnergyRate>? dispatchAwareRates = null;
                try
                {
                    dispatchAwareRates = await _ratesReader.GetDispatchAwareImportRatesAsync(dayStartUtc, dayEndUtc.AddDays(1));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not read Home Assistant's half hours to end the running rate override; guessing");
                }

                int revertMinute = PriceAnalysis.DetermineOverrideEndMinutes(publishedImportRates, now, active.Pence, dispatchAwareRates: dispatchAwareRates);
                runs[^1] = (active.Start, Math.Max(currentMinute + 1, revertMinute), active.Pence);
            }

            int restored = 0;
            List<AppliedOverride> existing = _overrides.Where(o => o.Date == now.Date).ToList();
            foreach ((int start, int end, double pence) in runs)
            {
                foreach ((int pieceStart, int pieceEnd) in SubtractCovered(start, end, existing))
                {
                    _overrides.Add(new AppliedOverride { Date = now.Date, StartMinute = pieceStart, EndMinute = pieceEnd, Pence = pence });
                    restored++;
                }
            }

            _overridesRestoredFor = now.Date;
            if (restored > 0)
            {
                _logger.LogInformation("Restored {Count} rate override(s) for today from the history of {Sensor}", restored, sensorId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not rebuild today's rate overrides from the sensor's history; will try again at the next push");
        }
    }

    /// <summary>
    /// The stretches of a day, up to <paramref name="currentMinute"/>, in which the sensor's rate differed from the published
    /// one, as (start minute, end minute exclusive, the sensor's pence). The current minute is included, so a run that reaches it ends at current + 1.
    /// </summary>
    internal static List<(int Start, int End, double Pence)> OverrideRunsFromSensorHistory(
        IReadOnlyList<NumericHistoryEntry> entries, List<PricingSlot> publishedSlots, DateTime localDay, int currentMinute)
    {
        List<(int Minute, double Pence)> sensor = [];
        foreach (NumericHistoryEntry entry in entries.OrderBy(e => e.LastChanged))
        {
            DateTime local = TimeZoneInfo.ConvertTimeFromUtc(entry.LastChanged.ToUniversalTime(), TimeZoneInfo.Local);
            int minute = Math.Clamp((int)(local - localDay).TotalMinutes, 0, currentMinute);
            sensor.Add((minute, entry.State * 100));
        }

        List<PricingSlot> published = publishedSlots.OrderBy(s => s.TimeMinutes).ToList();
        int limit = currentMinute + 1;
        SortedSet<int> boundaries = [0, limit];
        foreach ((int minute, double _) in sensor)
        {
            boundaries.Add(minute);
        }

        foreach (PricingSlot slot in published.Where(s => s.TimeMinutes > 0 && s.TimeMinutes < limit))
        {
            boundaries.Add(slot.TimeMinutes);
        }

        List<int> points = boundaries.ToList();
        List<(int Start, int End, double Pence)> runs = [];
        for (int i = 0; i + 1 < points.Count; i++)
        {
            int from = points[i];
            int to = points[i + 1];

            // Nothing recorded yet at the start of the stretch: say nothing about it.
            List<(int Minute, double Pence)> known = sensor.Where(s => s.Minute <= from).ToList();
            PricingSlot? publishedHere = published.LastOrDefault(s => s.TimeMinutes <= from);
            if (known.Count == 0 || publishedHere == null)
            {
                continue;
            }

            double sensorPence = known[^1].Pence;
            if (Math.Abs(sensorPence - publishedHere.ImportPrice) < OverrideTolerancePence)
            {
                continue;
            }

            if (runs.Count > 0 && runs[^1].End == from && Math.Abs(runs[^1].Pence - sensorPence) < 0.001)
            {
                runs[^1] = (runs[^1].Start, to, sensorPence);
            }
            else
            {
                runs.Add((from, to, sensorPence));
            }
        }

        return runs;
    }

    /// <summary>The parts of [start, end) that none of <paramref name="covered"/> already overrides.</summary>
    private static List<(int Start, int End)> SubtractCovered(int start, int end, List<AppliedOverride> covered)
    {
        List<(int Start, int End)> pieces = [(start, end)];
        foreach (AppliedOverride other in covered)
        {
            List<(int Start, int End)> next = [];
            foreach ((int pieceStart, int pieceEnd) in pieces)
            {
                if (other.EndMinute <= pieceStart || other.StartMinute >= pieceEnd)
                {
                    next.Add((pieceStart, pieceEnd));
                    continue;
                }

                if (other.StartMinute > pieceStart) next.Add((pieceStart, other.StartMinute));
                if (other.EndMinute < pieceEnd) next.Add((other.EndMinute, pieceEnd));
            }

            pieces = next;
        }

        return pieces;
    }

    internal async Task HandleRateChangeAsync(double? newSensorRate)
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            _logger.LogWarning("Cannot push rate override - HouseId not configured");
            return;
        }

        if (newSensorRate == null)
        {
            _logger.LogDebug("Sensor rate is null, skipping override");
            return;
        }

        try
        {
            // Sensor reports in £/kWh, Octopus API uses p/kWh — convert sensor to pence
            double sensorPencePerKwh = newSensorRate.Value * 100;

            DateTime now = _timeProvider.GetLocalNow().DateTime;
            int currentMinute = now.Hour * 60 + now.Minute;

            // The sensor has moved on, so an override pushed earlier for a rate it has now left ends here, whatever end
            // it was given then (2026-12-02: a 30-minute dispatch's override was guessed at an hour, the sensor went back
            // to the day rate at 11:00, and the stored prices kept the cheap rate to 11:30 until the next hourly push).
            _overrides.RemoveAll(o => o.Date < now.Date);
            bool endedOne = false;
            foreach (AppliedOverride pending in _overrides.Where(o => o.Date == now.Date && o.EndMinute > currentMinute))
            {
                pending.EndMinute = Math.Max(pending.StartMinute, currentMinute);
                endedOne = true;
            }

            _overrides.RemoveAll(o => o.EndMinute <= o.StartMinute);

            EnergyRate octopusRate = await _ratesReader.GetCurrentElectricityImportRateAsync();
            double octopusImportPrice = octopusRate.RateIncVat;

            // Compare in p/kWh with 0.1p tolerance
            if (Math.Abs(sensorPencePerKwh - octopusImportPrice) < 0.1)
            {
                _logger.LogDebug("Sensor rate matches Octopus rate ({Rate}p/kWh), no override needed", octopusImportPrice);
                if (endedOne)
                {
                    await PushPricingForDateAsync(now.Date);
                }

                return;
            }

            _logger.LogInformation(
                "Sensor rate ({SensorRate}p/kWh) differs from Octopus rate ({OctopusRate}p/kWh), pushing override",
                sensorPencePerKwh, octopusImportPrice);

            DateTime dayStartUtc = TimeZoneInfo.ConvertTimeToUtc(now.Date, TimeZoneInfo.Local);
            DateTime dayEndUtc = TimeZoneInfo.ConvertTimeToUtc(now.Date.AddDays(1), TimeZoneInfo.Local);
            List<EnergyRate> importRates = await _ratesReader.GetElectricityImportRatesAsync(dayStartUtc, dayEndUtc);
            List<EnergyRate>? dispatchAwareRates = await _ratesReader.GetDispatchAwareImportRatesAsync(dayStartUtc, dayEndUtc.AddDays(1));

            int revertMinute = PriceAnalysis.DetermineOverrideEndMinutes(
                importRates, now, sensorPencePerKwh, dispatchAwareRates: dispatchAwareRates);

            _overrides.Add(new AppliedOverride { Date = now.Date, StartMinute = currentMinute, EndMinute = revertMinute, Pence = sensorPencePerKwh });
            await PushPricingForDateAsync(now.Date);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling rate change override");
        }
    }
}
