using HomeAssistant.Services;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy;

internal class BatteryHistoryBackfillService
{
    private readonly ISignalRConnectionService _signalRConnection;
    private readonly HistoryService _historyService;
    private readonly IEnergyRateHistoryReader _rateHistory;
    private readonly IDeviceSettingsPersistenceService _deviceSettings;
    private readonly IBatteryRulesPersistenceService _rulesPersistence;
    private readonly IBatteryHistoryApiClient _historyApiClient;
    private readonly IBatteryPricingApiClient _pricingApiClient;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BatteryHistoryBackfillService> _logger;

    public BatteryHistoryBackfillService(
        ISignalRConnectionService signalRConnection,
        HistoryService historyService,
        IEnergyRateHistoryReader rateHistory,
        IDeviceSettingsPersistenceService deviceSettings,
        IBatteryRulesPersistenceService rulesPersistence,
        IBatteryHistoryApiClient historyApiClient,
        IBatteryPricingApiClient pricingApiClient,
        WebSynchronisationConfiguration configuration,
        TimeProvider timeProvider,
        ILogger<BatteryHistoryBackfillService> logger)
    {
        _signalRConnection = signalRConnection;
        _historyService = historyService;
        _rateHistory = rateHistory;
        _deviceSettings = deviceSettings;
        _rulesPersistence = rulesPersistence;
        _historyApiClient = historyApiClient;
        _pricingApiClient = pricingApiClient;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public void Initialize()
    {
        _signalRConnection.On<JsonElement>("backfill-battery-history", HandleBackfillRequestAsync);

        // Push today's full battery history on startup
        _ = BackfillTodayOnStartupAsync();
    }

    private async Task BackfillTodayOnStartupAsync()
    {
        try
        {
            // Small delay to let other services initialise (device settings, SignalR, etc.)
            await Task.Delay(TimeSpan.FromSeconds(10));

            if (string.IsNullOrEmpty(_configuration.HouseId))
            {
                _logger.LogWarning("Cannot push startup battery history - HouseId not configured");
                return;
            }

            DateTime now = _timeProvider.GetLocalNow().DateTime;
            _logger.LogInformation("Pushing battery history on startup for house {HouseId} (last 7 days)",
                _configuration.HouseId);

            // Send unsimplified data for the last 7 days so the chart has full resolution.
            // The daily Azure Function handles simplification for older data.
            for (int daysAgo = 6; daysAgo >= 0; daysAgo--)
            {
                string date = now.AddDays(-daysAgo).ToString("yyyy-MM-dd");
                await BackfillDateWithRetryAsync(_configuration.HouseId, date, simplify: false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error pushing today's battery history on startup");
        }
    }

    private async Task BackfillDateWithRetryAsync(string houseId, string date, bool simplify = true, int maxRetries = 3)
    {
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                await BackfillDateAsync(houseId, date, simplify);
                return;
            }
            catch (HttpRequestException ex)
            {
                if (attempt < maxRetries)
                {
                    int delaySeconds = (int)Math.Pow(2, attempt + 1); // 2s, 4s, 8s
                    _logger.LogWarning(ex, "Backfill for {Date} failed (attempt {Attempt}/{Max}), retrying in {Delay}s",
                        date, attempt + 1, maxRetries + 1, delaySeconds);
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
                }
                else
                {
                    _logger.LogError(ex, "Backfill for {Date} failed after {Max} attempts, giving up",
                        date, maxRetries + 1);
                }
            }
        }
    }

    private async Task HandleBackfillRequestAsync(JsonElement payload)
    {
        try
        {
            string? houseId = payload.TryGetProperty("houseId", out JsonElement houseIdElement)
                ? houseIdElement.GetString()
                : null;
            string? date = payload.TryGetProperty("date", out JsonElement dateElement)
                ? dateElement.GetString()
                : null;

            if (string.IsNullOrEmpty(houseId) || string.IsNullOrEmpty(date))
            {
                _logger.LogWarning("Received backfill request with missing houseId or date");
                return;
            }

            // Only process requests for our house
            if (!string.Equals(houseId, _configuration.HouseId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("Ignoring backfill request for house {HouseId} (we are {OurHouseId})",
                    houseId, _configuration.HouseId);
                return;
            }

            await BackfillDateAsync(houseId, date);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing battery history backfill");
        }
    }

    internal async Task BackfillDateAsync(string houseId, string date, bool simplify = true)
    {
        _logger.LogInformation("Processing backfill for house {HouseId} on {Date}", houseId, date);

        Shared.DeviceSettingsDto settings = await _deviceSettings.GetSettingsAsync();

        if (!DateOnly.TryParse(date, out DateOnly localDate))
        {
            _logger.LogWarning("Cannot parse date '{Date}' for backfill", date);
            return;
        }

        TimeZoneInfo localTimeZone = _timeProvider.LocalTimeZone;
        DateTime localMidnight = localDate.ToDateTime(TimeOnly.MinValue);
        DateTime localNextMidnight = localMidnight.AddDays(1);

        DateTime fromUtc = TimeZoneInfo.ConvertTimeToUtc(localMidnight, localTimeZone);
        DateTime toUtc = TimeZoneInfo.ConvertTimeToUtc(localNextMidnight, localTimeZone);

        // Backfill the stored prices of the requested day, when the rate history prices all of it
        // Returns the rate history so we can use it to protect battery points near price changes
        (IReadOnlyList<NumericHistoryEntry> importHistory, IReadOnlyList<NumericHistoryEntry> exportHistory) =
            await BackfillPricingAsync(houseId, localDate, settings);

        // Collect protected minutes: price change times + zone rule boundaries
        HashSet<int> protectedMinutes = CollectProtectedMinutes(
            importHistory, exportHistory, fromUtc, toUtc, localMidnight, localTimeZone);

        _logger.LogDebug("Collected {Count} protected minutes for {Date}", protectedMinutes.Count, date);

        // Backfill battery history for just the requested date
        // (this triggers the "battery-history-replaced" notification which makes the frontend reload)
        await BackfillBatteryHistoryAsync(houseId, date, settings, fromUtc, toUtc, localMidnight, localTimeZone, protectedMinutes, simplify);
    }

    private async Task BackfillBatteryHistoryAsync(
        string houseId, string date, Shared.DeviceSettingsDto settings,
        DateTime fromUtc, DateTime toUtc,
        DateTime localMidnight, TimeZoneInfo localTimeZone, HashSet<int> protectedMinutes,
        bool simplify = true)
    {
        string? batteryEntityId = settings.Battery?.BatteryChargePercentSensorId;

        if (string.IsNullOrEmpty(batteryEntityId))
        {
            _logger.LogWarning("Cannot backfill battery history - BatteryChargePercentSensorId not configured");
            return;
        }

        _logger.LogDebug("Querying HA battery history for entity {EntityId} from {From} to {To}",
            batteryEntityId, fromUtc, toUtc);

        // Use text history so we can skip unparseable states ("unavailable", "unknown", etc.)
        IReadOnlyList<HistoryTextEntry> haTextHistory = await _historyService.GetEntityTextHistory(
            batteryEntityId, fromUtc, toUtc);

        List<NumericHistoryEntry> haHistory = haTextHistory
            .Where(e => double.TryParse(e.State, out _))
            .Select(e => new NumericHistoryEntry
            {
                LastChanged = e.LastChanged,
                State = double.Parse(e.State!)
            })
            .ToList();

        if (haHistory.Count == 0)
        {
            _logger.LogInformation("No valid HA battery history found for entity {EntityId} on {Date} ({Count} raw entries skipped)",
                batteryEntityId, date, haTextHistory.Count);
            return;
        }

        _logger.LogInformation("Retrieved {Count} valid HA battery history points on {Date} ({Count2} raw, {Skipped} skipped)",
            haHistory.Count, date, haTextHistory.Count, haTextHistory.Count - haHistory.Count);

        List<BackfillPoint> backfillPoints;

        if (simplify)
        {
            List<(DateTimeOffset Timestamp, double BatteryPercent)> simplified =
                BatteryHistorySimplifier.Simplify(
                    haHistory,
                    tolerancePercent: 1.0,
                    protectedMinutes: protectedMinutes.Count > 0 ? protectedMinutes : null,
                    localMidnight: localMidnight,
                    localTimeZone: localTimeZone);

            _logger.LogInformation("Simplified battery history {Original} → {Simplified} points for {Date}",
                haHistory.Count, simplified.Count, date);

            backfillPoints = simplified
                .Select(p => new BackfillPoint
                {
                    BatteryPercent = p.BatteryPercent,
                    RecordedAtUtc = p.Timestamp
                })
                .ToList();
        }
        else
        {
            _logger.LogInformation("Sending unsimplified battery history ({Count} points) for {Date}",
                haHistory.Count, date);

            backfillPoints = haHistory
                .Select(e => new BackfillPoint
                {
                    BatteryPercent = e.State,
                    RecordedAtUtc = e.LastChanged
                })
                .ToList();
        }

        // The Functions app merges these into the stored day (it keeps the app's ten-minute readings: HOME-ASSISTANT.md gotcha 57), but a
        // day the recorder has lost the start of (it keeps about ten days) must still not be replaced by its tail (StoredHistoryRules).
        List<DateTimeOffset>? storedTimes = await _historyApiClient.GetStoredBatteryHistoryTimesAsync(houseId, date);
        if (!StoredHistoryRules.BatteryHistoryMayReplace(storedTimes, [.. backfillPoints.Select(p => p.RecordedAtUtc)], out string historyReason))
        {
            _logger.LogInformation("Left the stored battery history for {Date} as it is: {Reason}", date, historyReason);
            return;
        }

        await _historyApiClient.ReplaceBatteryHistoryAsync(houseId, date, backfillPoints);

        _logger.LogInformation("Successfully backfilled battery history for house {HouseId} on {Date} ({Count} points)",
            houseId, date, backfillPoints.Count);
    }

    /// <summary>
    /// Rewrites the stored prices of the one requested day from the rate sensors' history, when that history can price the whole of it.
    ///
    /// This used to rewrite the **whole month** of the requested date from one query, and the startup backfill asks for each of the last
    /// seven days, so every restart re-posted the month seven times. The recorder keeps about ten days and the Octopus reader only reaches a
    /// week back, so for every day of the month before that, and for every day not yet begun, there was no history, and the day was built
    /// anyway: <see cref="FindRateAtTime"/> answers "the first rate I have" when nothing is older, so the whole stretch was stamped with one
    /// flat price. Read from production 2026-12-03: every month back to February 2026 was a single point outside its last days (the owner's
    /// 1-22 November at 35.62p all day, with no 7.6p night; Kevin's at 25.63p, with no Flux windows), and 4-31 December carried the rate
    /// the sensor had at the moment of the restart (7.6p, a dispatch). HOME-ASSISTANT.md gotcha 55.
    ///
    /// Now a day is posted only when it has ended (today is the push service's, a later day is nobody's yet) and **both** sides are priced
    /// throughout it, whether by the sensor's own numeric states or by the gaps Octopus filled (<see cref="EnergyRateHistory.IsPricedThroughout"/>).
    /// Anything else is left alone, so what is stored stays as it was. The history asked for is the day with a day either side (the rate at the
    /// day's start may have begun the day before), which also stops the rate reader being asked to fill weeks it can never price.
    /// </summary>
    internal async Task<(IReadOnlyList<NumericHistoryEntry> ImportHistory, IReadOnlyList<NumericHistoryEntry> ExportHistory)> BackfillPricingAsync(
        string houseId, DateOnly requestedDate, Shared.DeviceSettingsDto settings)
    {
        IReadOnlyList<NumericHistoryEntry> emptyList = [];
        string? importRateEntityId = settings.Battery?.ElectricityRateSensorId;
        string? exportRateEntityId = settings.Battery?.ExportRateSensorId;

        if (string.IsNullOrEmpty(importRateEntityId) && string.IsNullOrEmpty(exportRateEntityId))
        {
            _logger.LogDebug("No rate sensors configured, skipping pricing backfill");
            return (emptyList, emptyList);
        }

        TimeZoneInfo localTimeZone = _timeProvider.LocalTimeZone;

        DateTime dayLocalMidnight = requestedDate.ToDateTime(TimeOnly.MinValue);
        DateTime dayFromUtc = TimeZoneInfo.ConvertTimeToUtc(dayLocalMidnight, localTimeZone);
        DateTime dayToUtc = TimeZoneInfo.ConvertTimeToUtc(dayLocalMidnight.AddDays(1), localTimeZone);

        // A day either side, so the rate at midnight, which may have begun the day before, is known.
        DateTime paddedFromUtc = dayFromUtc.AddHours(-24);
        DateTime paddedToUtc = dayToUtc.AddHours(24);

        _logger.LogInformation("Querying HA rate history for {Date}", requestedDate);

        // Read through the rate-history reader, not as plain numbers: "unavailable" would otherwise become a
        // price of 0 (HOME-ASSISTANT.md gotcha 36, which wrote a 0p slot into 2026-11-10's stored prices).
        EnergyRateHistory? importRates = null;
        EnergyRateHistory? exportRates = null;
        IReadOnlyList<NumericHistoryEntry> importHistory = [];
        IReadOnlyList<NumericHistoryEntry> exportHistory = [];

        if (!string.IsNullOrEmpty(importRateEntityId))
        {
            importRates = await _rateHistory.GetAsync(importRateEntityId, isExport: false, paddedFromUtc, paddedToUtc);
            importHistory = importRates.Entries;
            _logger.LogInformation("Retrieved {Count} HA import rate history points for {Date}", importHistory.Count, requestedDate);
        }

        if (!string.IsNullOrEmpty(exportRateEntityId))
        {
            exportRates = await _rateHistory.GetAsync(exportRateEntityId, isExport: true, paddedFromUtc, paddedToUtc);
            exportHistory = exportRates.Entries;
            _logger.LogInformation("Retrieved {Count} HA export rate history points for {Date}", exportHistory.Count, requestedDate);
        }

        // Today is ElectricityRatePushService's (it has Octopus's forecast for the slots still to come, which sensor history does
        // not), and a later day has no history at all: a request for either must not post anything.
        DateOnly today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        if (requestedDate >= today)
        {
            return (importHistory, exportHistory);
        }

        if (importRates == null || exportRates == null
            || !importRates.IsPricedThroughout(dayFromUtc, dayToUtc)
            || !exportRates.IsPricedThroughout(dayFromUtc, dayToUtc))
        {
            _logger.LogInformation(
                "Left the stored prices for {Date} as they are: the rate history does not price the whole day", requestedDate);
            return (importHistory, exportHistory);
        }

        List<PricingSlot> slots = BuildPricingSlotsFromHistory(
            importHistory, exportHistory, dayLocalMidnight, dayFromUtc, dayToUtc, localTimeZone);

        if (slots.Count == 0)
        {
            _logger.LogDebug("No pricing slots for {Date}, skipping", requestedDate);
            return (importHistory, exportHistory);
        }

        string dateKey = requestedDate.ToString("yyyy-MM-dd");

        // Never replace stored history with less (StoredHistoryRules): what is stored may hold price changes (a dispatch, a cheap window)
        // that a rebuilt day could not see, and the Functions app deletes the day before it saves the new one.
        List<PricingSlot>? stored = await _pricingApiClient.GetPricingAsync(houseId, dateKey);
        if (!StoredHistoryRules.PricingMayReplace(stored, slots, out string pricingReason))
        {
            _logger.LogInformation("Left the stored prices for {Date} as they are: {Reason}", requestedDate, pricingReason);
            return (importHistory, exportHistory);
        }

        await _pricingApiClient.PostPricingAsync(houseId, dateKey, slots);

        _logger.LogInformation("Successfully backfilled pricing for house {HouseId} on {Date}", houseId, requestedDate);

        return (importHistory, exportHistory);
    }

    /// <summary>
    /// Converts raw HA sensor history entries into PricingSlots for a single day.
    /// Uses padded history (before/after the day) so the rate at midnight boundaries is known.
    /// Each entry's new rate is captured directly at its change-time minute to avoid
    /// truncation errors from re-looking up rates at reconstructed timestamps.
    /// </summary>
    internal static List<PricingSlot> BuildPricingSlotsFromHistory(
        IReadOnlyList<NumericHistoryEntry> importHistory,
        IReadOnlyList<NumericHistoryEntry> exportHistory,
        DateTime localMidnight,
        DateTime fromUtc,
        DateTime toUtc,
        TimeZoneInfo localTimeZone)
    {
        // A side with no history at all has no price, not a price of 0: the day is left out and its stored prices stay as
        // they were. (FindRateAtTime answers 0 for an empty history, which would have written 0p over a whole month.)
        if (importHistory.Count == 0 || exportHistory.Count == 0)
        {
            return [];
        }

        // Sort both histories by timestamp to guarantee chronological order
        List<NumericHistoryEntry> sortedImport = importHistory.OrderBy(e => e.LastChanged).ToList();
        List<NumericHistoryEntry> sortedExport = exportHistory.OrderBy(e => e.LastChanged).ToList();

        // Build a map of minute → (importRate, exportRate) directly from entries.
        // Each entry records its NEW rate at the truncated minute, avoiding the need to
        // re-look up rates at reconstructed timestamps (which can be off by up to 59s).
        SortedDictionary<int, (double? ImportRate, double? ExportRate)> rateChanges = new();

        // Seed minute 0 so it's always present (rates filled in below)
        rateChanges[0] = (null, null);

        // Record import rate changes within the day
        foreach (NumericHistoryEntry entry in sortedImport)
        {
            DateTime entryUtc = entry.LastChanged.ToUniversalTime();
            if (entryUtc >= fromUtc && entryUtc < toUtc)
            {
                DateTime entryLocal = TimeZoneInfo.ConvertTimeFromUtc(entryUtc, localTimeZone);
                int minutes = (int)(entryLocal - localMidnight).TotalMinutes;
                if (minutes >= 0 && minutes < 1440)
                {
                    rateChanges.TryGetValue(minutes, out (double? ImportRate, double? ExportRate) existing);
                    rateChanges[minutes] = (entry.State * 100, existing.ExportRate);
                }
            }
        }

        // Record export rate changes within the day
        foreach (NumericHistoryEntry entry in sortedExport)
        {
            DateTime entryUtc = entry.LastChanged.ToUniversalTime();
            if (entryUtc >= fromUtc && entryUtc < toUtc)
            {
                DateTime entryLocal = TimeZoneInfo.ConvertTimeFromUtc(entryUtc, localTimeZone);
                int minutes = (int)(entryLocal - localMidnight).TotalMinutes;
                if (minutes >= 0 && minutes < 1440)
                {
                    rateChanges.TryGetValue(minutes, out (double? ImportRate, double? ExportRate) existing);
                    rateChanges[minutes] = (existing.ImportRate, entry.State * 100);
                }
            }
        }

        // Walk the timeline, carrying forward the most recent known rate.
        // Rates at midnight come from FindRateAtTime (using padded history).
        double currentImport = FindRateAtTime(sortedImport, fromUtc) * 100;
        double currentExport = FindRateAtTime(sortedExport, fromUtc) * 100;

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
    /// Collects minutes-from-midnight that represent important transition points:
    /// price changes (import/export rate changes) and zone rule boundaries.
    /// Battery history points near these times are preserved during simplification.
    /// </summary>
    private HashSet<int> CollectProtectedMinutes(
        IReadOnlyList<NumericHistoryEntry> importHistory,
        IReadOnlyList<NumericHistoryEntry> exportHistory,
        DateTime fromUtc, DateTime toUtc,
        DateTime localMidnight, TimeZoneInfo localTimeZone)
    {
        HashSet<int> protectedMinutes = [];

        // Price change times within the day
        foreach (NumericHistoryEntry entry in importHistory)
        {
            DateTime entryUtc = entry.LastChanged.ToUniversalTime();
            if (entryUtc >= fromUtc && entryUtc < toUtc)
            {
                DateTime entryLocal = TimeZoneInfo.ConvertTimeFromUtc(entryUtc, localTimeZone);
                int minutes = (int)(entryLocal - localMidnight).TotalMinutes;
                if (minutes >= 0 && minutes < 1440)
                    protectedMinutes.Add(minutes);
            }
        }

        foreach (NumericHistoryEntry entry in exportHistory)
        {
            DateTime entryUtc = entry.LastChanged.ToUniversalTime();
            if (entryUtc >= fromUtc && entryUtc < toUtc)
            {
                DateTime entryLocal = TimeZoneInfo.ConvertTimeFromUtc(entryUtc, localTimeZone);
                int minutes = (int)(entryLocal - localMidnight).TotalMinutes;
                if (minutes >= 0 && minutes < 1440)
                    protectedMinutes.Add(minutes);
            }
        }

        // Zone rule boundaries (fixed-time rules)
        try
        {
            BatteryZoneRules rules = _rulesPersistence.GetRulesAsync().GetAwaiter().GetResult();
            foreach (BatteryZoneRule rule in rules.Rules)
            {
                if (rule.StartTime.Type == TimeDefinitionType.FixedTime && rule.StartTime.FixedTimeMinutes.HasValue)
                    protectedMinutes.Add(rule.StartTime.FixedTimeMinutes.Value);

                if (rule.EndTime.Type == TimeDefinitionType.FixedTime && rule.EndTime.FixedTimeMinutes.HasValue)
                    protectedMinutes.Add(rule.EndTime.FixedTimeMinutes.Value);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fetch zone rules for protected minutes, continuing without them");
        }

        return protectedMinutes;
    }

    /// <summary>
    /// Finds the rate that was active at a given UTC time by finding the most recent
    /// entry at or before the target time. Used only for midnight boundary lookups where
    /// the target time is an exact boundary (no sub-minute truncation).
    /// If no entry exists before the target time, falls back to the first available entry's rate
    /// (the earliest known rate is the best approximation when history doesn't extend far enough back).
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

        // If no entry existed at or before the target time, use the first entry's rate.
        // This handles the case where HA history doesn't extend far enough back
        // (e.g. start of month with purged history).
        if (!found && sortedHistory.Count > 0)
        {
            rate = sortedHistory[0].State;
        }

        return rate;
    }
}
