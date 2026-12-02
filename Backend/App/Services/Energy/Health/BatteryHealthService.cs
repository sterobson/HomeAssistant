using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Health;

/// <summary>
/// Keeps the battery health rows up to date (2026-12-02). Once a day (03:00 local, so the hours after midnight that tell a
/// swing across midnight whether it ended are in) and at start-up it works out each missing day:
/// <list type="bullet">
/// <item>the last week or so from Home Assistant's own readings (the recorder, every 15 seconds), where charge and discharge are told apart exactly;</item>
/// <item>older days from what the Functions app stored (hourly net energy and the state-of-charge readings), marked "history";</item>
/// <item>at the first start-up, as far back as that stored history goes (it stops after 14 days in a row with nothing).</item>
/// </list>
/// It only reads Home Assistant and writes to the Functions app; it never commands the battery or the inverter. The inverter's
/// own lifetime counters and state of health are read too when the integration exposes them (they are disabled by default in
/// the SolaX integration), and are simply left out when it does not.
/// </summary>
internal class BatteryHealthService
{
    /// <summary>Days older than this are read from the stored history: the recorder keeps about ten.</summary>
    internal static readonly TimeSpan RecorderReach = TimeSpan.FromDays(9);

    /// <summary>The daily pass runs at this local hour.</summary>
    internal const int DailyHour = 3;

    /// <summary>A first backfill stops walking back after this many days in a row with nothing stored.</summary>
    internal const int EmptyDaysToStop = 14;

    /// <summary>The last days of the recorder window are always worked out again: the latest ones may have lacked the hours after them.</summary>
    internal const int RecomputeLatestDays = 2;

    internal const string DefaultLifetimeChargeId = "sensor.solax_inverter_battery_input_energy_total";
    internal const string DefaultLifetimeDischargeId = "sensor.solax_inverter_battery_output_energy_total";
    internal const string DefaultStateOfHealthId = "sensor.solax_inverter_battery_state_of_health";

    private static readonly DateOnly EarliestPossibleDay = new(2024, 1, 1);

    private readonly HistoryService _recorder;
    private readonly IDeviceSettingsPersistenceService _deviceSettings;
    private readonly IBatteryHealthApiClient _api;
    private readonly IEnergyHistoryApiClient _energyHistory;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BatteryHealthService> _logger;
    private readonly IGracefulShutdownService _shutdownService;
    private bool _firstPass = true;

    public BatteryHealthService(
        HistoryService recorder,
        IDeviceSettingsPersistenceService deviceSettings,
        IBatteryHealthApiClient api,
        IEnergyHistoryApiClient energyHistory,
        WebSynchronisationConfiguration configuration,
        TimeProvider timeProvider,
        ILogger<BatteryHealthService> logger,
        IGracefulShutdownService shutdownService)
    {
        _recorder = recorder;
        _deviceSettings = deviceSettings;
        _api = api;
        _energyHistory = energyHistory;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _logger = logger;
        _shutdownService = shutdownService;
    }

    public void Initialize()
    {
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        CancellationToken shutdown = _shutdownService.ShutdownToken;
        try
        {
            // Let the settings and the other start-up work finish first
            await Task.Delay(TimeSpan.FromSeconds(90), shutdown);
            while (!shutdown.IsCancellationRequested)
            {
                bool done = false;
                for (int attempt = 0; attempt < 4 && !done && !shutdown.IsCancellationRequested; attempt++)
                {
                    try
                    {
                        done = await RunPassAsync(shutdown);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Battery health pass failed");
                    }

                    if (!done)
                    {
                        await Task.Delay(TimeSpan.FromMinutes(15), shutdown);
                    }
                }

                await Task.Delay(DelayUntilNextRun(_timeProvider.GetLocalNow().DateTime), shutdown);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down
        }
    }

    /// <summary>How long until the next 03:00 local.</summary>
    internal static TimeSpan DelayUntilNextRun(DateTime localNow)
    {
        DateTime next = localNow.Date.AddHours(DailyHour);
        if (next <= localNow)
        {
            next = next.AddDays(1);
        }

        return next - localNow;
    }

    /// <summary>One pass: works out every missing day and stores it. False when it could not start (settings or the Functions app unreachable), so the caller can try again later.</summary>
    internal async Task<bool> RunPassAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            _logger.LogWarning("Battery health: no house ID is configured");
            return false;
        }

        DeviceSettingsDto settings = await _deviceSettings.GetSettingsAsync();
        BatterySettingsDto? battery = settings.Battery;
        string? powerId = !string.IsNullOrEmpty(settings.RealtimePower?.BatteryPowerSensorId)
            ? settings.RealtimePower!.BatteryPowerSensorId
            : battery?.TotalBatteryPowerChargeSensorId;
        string? socId = battery?.BatteryChargePercentSensorId;
        double capacity = BatteryHealthCalculator.CapacityForCycles(battery);
        if (string.IsNullOrEmpty(socId))
        {
            _logger.LogWarning("Battery health: no battery charge sensor is configured, so nothing can be worked out");
            return false;
        }

        List<BatteryHealthDayDto>? existing = await _api.GetDaysAsync(_configuration.HouseId, indexOnly: true);
        if (existing == null)
        {
            return false;
        }

        TimeZoneInfo zone = _timeProvider.LocalTimeZone;
        DateTime nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        DateOnly today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        DateOnly yesterday = today.AddDays(-1);
        Dictionary<DateOnly, string> have = existing
            .Where(d => DateOnly.TryParseExact(d.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            .ToDictionary(d => DateOnly.ParseExact(d.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture), d => d.Source);

        // Days the recorder still covers: the latest couple are always redone, the others only if missing or made from history
        List<DateOnly> recorderDays = [];
        for (DateOnly day = yesterday; day >= yesterday.AddDays(-9); day = day.AddDays(-1))
        {
            (DateTime dayStart, _) = BatteryHealthCalculator.LocalDayBoundsUtc(day, zone);
            if (dayStart - BatteryHealthCalculator.LookBack < nowUtc - RecorderReach)
            {
                break;
            }

            bool recent = day >= yesterday.AddDays(-(RecomputeLatestDays - 1));
            if (recent || !have.TryGetValue(day, out string? source) || source != "recorder")
            {
                recorderDays.Add(day);
            }
        }

        DateOnly oldestRecorderDay = recorderDays.Count > 0 ? recorderDays.Min() : yesterday.AddDays(1);
        int stored = 0;
        int failed = 0;
        List<DateOnly> historyDays = HistoryDaysToDo(have, oldestRecorderDay, out DateOnly walkBackFrom);
        Dictionary<DateOnly, StoredHistoryDay> cache = [];

        // The older days first, so a first backfill fills in order
        foreach (DateOnly day in historyDays.OrderBy(d => d))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await StoreHistoryDayAsync(day, cache, zone, capacity, nowUtc))
            {
                stored++;
            }
        }

        // First start-up: keep going back for as long as the stored history has anything
        if (_firstPass)
        {
            int empty = 0;
            for (DateOnly day = walkBackFrom; day >= EarliestPossibleDay && empty < EmptyDaysToStop; day = day.AddDays(-1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (have.ContainsKey(day))
                {
                    empty = 0;
                    continue;
                }

                if (await StoreHistoryDayAsync(day, cache, zone, capacity, nowUtc))
                {
                    stored++;
                    empty = 0;
                }
                else
                {
                    empty++;
                }
            }
        }

        foreach (DateOnly day in recorderDays.OrderBy(d => d))
        {
            cancellationToken.ThrowIfCancellationRequested();
            BatteryHealthDayDto? row = await ComputeFromRecorderAsync(day, powerId, socId, battery, capacity, zone, nowUtc);
            row ??= await ComputeFromHistoryAsync(day, cache, zone, capacity, nowUtc);
            if (row == null)
            {
                failed++;
                continue;
            }

            if (await _api.PostDayAsync(_configuration.HouseId, row))
            {
                stored++;
                _logger.LogInformation(
                    "Battery health {Date} ({Source}): charged {Charged:F2} kWh, discharged {Discharged:F2} kWh, {Cycles:F2} cycles, {Samples} capacity samples",
                    row.Date, row.Source, row.ChargedKwh, row.DischargedKwh, row.FullCycles, row.Samples.Count);
            }
            else
            {
                failed++;
            }
        }

        _firstPass = false;
        _logger.LogInformation("Battery health pass: {Stored} days stored, {Failed} could not be worked out", stored, failed);
        return true;
    }

    /// <summary>The older days to work out from stored history: those missing between the oldest stored day and the recorder's reach.</summary>
    private static List<DateOnly> HistoryDaysToDo(Dictionary<DateOnly, string> have, DateOnly oldestRecorderDay, out DateOnly walkBackFrom)
    {
        DateOnly lastHistoryDay = oldestRecorderDay.AddDays(-1);
        List<DateOnly> todo = [];
        if (have.Count == 0)
        {
            walkBackFrom = lastHistoryDay;
            return todo;
        }

        DateOnly first = have.Keys.Min();
        walkBackFrom = first.AddDays(-1);
        for (DateOnly day = first; day <= lastHistoryDay; day = day.AddDays(1))
        {
            if (!have.ContainsKey(day))
            {
                todo.Add(day);
            }
        }

        return todo;
    }

    private async Task<bool> StoreHistoryDayAsync(DateOnly day, Dictionary<DateOnly, StoredHistoryDay> cache, TimeZoneInfo zone, double capacity, DateTime nowUtc)
    {
        BatteryHealthDayDto? row = await ComputeFromHistoryAsync(day, cache, zone, capacity, nowUtc);
        return row != null && await _api.PostDayAsync(_configuration.HouseId, row);
    }

    private async Task<BatteryHealthDayDto?> ComputeFromHistoryAsync(DateOnly day, Dictionary<DateOnly, StoredHistoryDay> cache, TimeZoneInfo zone, double capacity, DateTime nowUtc)
    {
        for (int offset = -1; offset <= 1; offset++)
        {
            await EnsureStoredAsync(day.AddDays(offset), cache);
        }

        return BatteryHealthBackfill.ComputeDay(day, cache, zone, capacity, nowUtc);
    }

    private async Task EnsureStoredAsync(DateOnly date, Dictionary<DateOnly, StoredHistoryDay> cache)
    {
        if (cache.ContainsKey(date))
        {
            return;
        }

        StoredHistoryDay stored = new();
        string key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        List<EnergyBackfillPoint>? points = await _energyHistory.GetDayAsync(_configuration.HouseId, key);
        foreach (EnergyBackfillPoint point in points ?? [])
        {
            if (point.Hour is >= 0 and < 24)
            {
                stored.NetKwhByHour[point.Hour] = point.BatteryKwh;
            }
        }

        List<SocReading>? readings = await _api.GetSocReadingsAsync(_configuration.HouseId, key);
        stored.Soc.AddRange(readings ?? []);
        cache[date] = stored;
    }

    private async Task<BatteryHealthDayDto?> ComputeFromRecorderAsync(
        DateOnly day, string? powerId, string socId, BatterySettingsDto? battery, double capacity, TimeZoneInfo zone, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(powerId))
        {
            return null;
        }

        try
        {
            (DateTime dayStart, DateTime dayEnd) = BatteryHealthCalculator.LocalDayBoundsUtc(day, zone);
            DateTime from = dayStart - BatteryHealthCalculator.LookBack;
            DateTime to = dayEnd + BatteryHealthCalculator.LookAhead;
            if (to > nowUtc)
            {
                to = nowUtc;
            }

            IReadOnlyList<NumericHistoryEntry> power = await _recorder.GetEntityNumericHistory(powerId, from, to);
            if (power.Count == 0)
            {
                return null;
            }

            List<HourlyBatteryEnergy> hours = BatteryHealthCalculator.HourlyFromPower(power, from, to);
            List<SocReading> soc = await ReadSocAsync(socId, from - BatteryHealthCalculator.MaximumSocGap, to);
            BatteryHealthDayDto row = BatteryHealthCalculator.ComputeDay(day, zone, hours, soc, capacity, "recorder", nowUtc);

            row.LifetimeChargedKwh = await ReadNumberAsync(Id(battery?.BatteryLifetimeChargeEnergySensorId, DefaultLifetimeChargeId), dayEnd);
            row.LifetimeDischargedKwh = await ReadNumberAsync(Id(battery?.BatteryLifetimeDischargeEnergySensorId, DefaultLifetimeDischargeId), dayEnd);
            row.InverterStateOfHealthPercent = await ReadNumberAsync(Id(battery?.BatteryStateOfHealthSensorId, DefaultStateOfHealthId), dayEnd);
            return row;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Battery health: could not read the recorder for {Date}; the stored history is used instead", day);
            return null;
        }
    }

    internal static string Id(string? configured, string fallback) => string.IsNullOrWhiteSpace(configured) ? fallback : configured;

    /// <summary>The state-of-charge readings, skipping "unavailable" and the like (reading them as numbers would turn them into 0%).</summary>
    private async Task<List<SocReading>> ReadSocAsync(string entityId, DateTime from, DateTime to)
    {
        IReadOnlyList<HistoryTextEntry> entries = await _recorder.GetEntityTextHistory(entityId, from, to);
        return [.. entries
            .Where(e => double.TryParse(e.State, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            .Select(e => new SocReading(e.LastChanged.ToUniversalTime(), double.Parse(e.State!, CultureInfo.InvariantCulture)))];
    }

    /// <summary>
    /// The last number an entity held before <paramref name="atUtc"/>, or null when it has none: it does not exist, is disabled
    /// (Home Assistant answers with nothing), or only ever said "unknown" or "unavailable". Zero counts as none: a counter that
    /// reads 0 is not counting, and a state of health of 0 is not a reading.
    /// </summary>
    private async Task<double?> ReadNumberAsync(string entityId, DateTime atUtc)
    {
        try
        {
            IReadOnlyList<HistoryTextEntry> entries = await _recorder.GetEntityTextHistory(entityId, atUtc.AddHours(-6), atUtc);
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (double.TryParse(entries[i].State, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                {
                    return value > 0 ? value : null;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Battery health: {EntityId} could not be read", entityId);
        }

        return null;
    }
}
