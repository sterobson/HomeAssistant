using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>Where the planner gets the factors it multiplies its forecasts by (owner, 2026-12-02).</summary>
public interface IForecastTuning
{
    /// <summary>
    /// The factors to plan with now: the tuned ones when the owner's switch is on (the default), the constants
    /// (<see cref="ForecastFactors.Constants"/>) when it is off. Before enough days have been measured the tuned ones are
    /// the constants too.
    /// </summary>
    Task<ForecastFactors> GetFactorsAsync();

    /// <summary>What the battery page shows: the factors in force and the error behind them. A new object whenever anything in it changes.</summary>
    ForecastTuningDto? Status { get; }

    /// <summary>
    /// Records tomorrow's day-ahead forecast from the evening, measures the days that have finished, and adjusts the factors
    /// (once a local day). Safe to call as often as the controller likes and never throws: any failure leaves the factors as they were.
    /// </summary>
    Task RunAsync(IAutoPlanService plans, DateTimeOffset now);
}

/// <summary>What is kept on disk: the pending day-ahead forecasts, the measured days, and the factors.</summary>
public class ForecastTuningState
{
    public ForecastFactors Factors { get; set; } = ForecastFactors.Constants;

    /// <summary>Where the evidence puts the factors (not step-limited), for the page.</summary>
    public ForecastFactors Target { get; set; } = ForecastFactors.Constants;

    /// <summary>Day-ahead forecasts waiting for their day to finish, keyed by date.</summary>
    public List<DayForecastRecord> Pending { get; set; } = [];

    /// <summary>The most recent <see cref="ForecastTuning.WindowDays"/> measured days.</summary>
    public List<TunedDay> Days { get; set; } = [];

    /// <summary>The local date of the last adjustment, 'yyyy-MM-dd': factors move at most once a day.</summary>
    public string? LastAdjustedOn { get; set; }

    /// <summary>The latest changes (newest first).</summary>
    public List<TuningChangeDto> Changes { get; set; } = [];

    /// <summary>Dates ever recorded or measured, so a restart never records the same day twice (kept for the window).</summary>
    public List<string> Handled { get; set; } = [];
}

public interface IForecastTuningStore
{
    /// <summary>The saved state, or null when there is none or it cannot be read (the caller then starts from the constants).</summary>
    ForecastTuningState? Load();

    void Save(ForecastTuningState state);
}

/// <summary>The state in <c>forecast-tuning.json</c> in the local cache folder (so in <c>/data</c> on the add-on, which survives its restarts).</summary>
internal sealed class ForecastTuningStore : IForecastTuningStore
{
    private const string FileName = "forecast-tuning.json";
    private readonly ILogger<ForecastTuningStore> _logger;
    private readonly string _path;

    public ForecastTuningStore(ILogger<ForecastTuningStore> logger)
    {
        _logger = logger;
        _path = Path.Combine(LocalStorageFolder.Resolve(), FileName);
    }

    public ForecastTuningState? Load()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<ForecastTuningState>(File.ReadAllText(_path)) : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read the forecast tuning from {Path}; starting again from the constants", _path);
            return null;
        }
    }

    public void Save(ForecastTuningState state)
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(state));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the forecast tuning to {Path}", _path);
        }
    }
}

/// <summary>
/// Makes the planner's forecasts tune themselves from how wrong they have been (owner, 2026-12-02). Each evening from
/// <see cref="ForecastSnapshots.SnapshotHour"/> it stores tomorrow's raw forecasts (<see cref="DayForecastRecord"/>); after
/// the day it reads what really happened, measures the difference (<see cref="ForecastTuning"/>), and once a local day moves
/// the factors a small step towards what the last <see cref="ForecastTuning.WindowDays"/> days say. The measuring is off the
/// control path (the controller starts it without waiting) and nothing here can throw into it: an unreadable file, missing
/// history or an exception leaves the factors as they were, the constants if there never were any.
///
/// The owner's switch is the device setting <c>battery.forecastTuning</c> (on unless set false). Off, the planner gets the
/// constants, but the measuring carries on so that switching it on again has the days it needs.
/// </summary>
internal sealed class ForecastTuningService : IForecastTuning
{
    /// <summary>A forecast whose day is not measured within this many days is dropped (the charger's history, which the car's energy comes from, is kept ~10 days).</summary>
    private const int PendingDays = 8;

    /// <summary>How many changes the page lists.</summary>
    private const int ChangesKept = 8;

    private readonly IForecastTuningStore _store;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ForecastTuningService> _logger;
    private readonly SemaphoreSlim _running = new(1, 1);
    private ForecastTuningState? _state;
    private bool _enabled = true;
    private bool _solarEnabled;

    /// <summary>
    /// A finished day whose history cannot be read is tried again, but not on every control pass (RunAsync is called with each):
    /// every try is a Functions call and a recorder query, during exactly the outage that made it fail.
    /// </summary>
    internal static readonly TimeSpan MeasureRetryInterval = TimeSpan.FromMinutes(30);

    private DateTimeOffset _measuredAt = DateTimeOffset.MinValue;

    public ForecastTuningDto? Status { get; private set; }

    public ForecastTuningService(IForecastTuningStore store, IDeviceSettingsPersistenceService settings, TimeProvider timeProvider,
        ILogger<ForecastTuningService> logger)
    {
        _store = store;
        _settings = settings;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<ForecastFactors> GetFactorsAsync()
    {
        try
        {
            await ReadEnabledAsync();
            EnsureLoaded();
            return Effective(_state!);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the forecast tuning; planning with the constants");
            return ForecastFactors.Constants;
        }
    }

    /// <summary>The saved factors, or the constants if anything in them is out of bounds or not a number (a hand-edited or damaged file).</summary>
    internal static ForecastFactors Clean(ForecastFactors factors) =>
        double.IsFinite(factors.Use) && factors.Use is >= ForecastTuning.UseMinimum and <= ForecastTuning.UseMaximum
        && double.IsFinite(factors.SolarSunny) && factors.SolarSunny is >= ForecastTuning.SolarMinimum and <= ForecastTuning.SolarMaximum
        && double.IsFinite(factors.SolarDull) && factors.SolarDull is >= ForecastTuning.SolarMinimum and <= ForecastTuning.SolarMaximum
        && double.IsFinite(factors.SunnyAboveKwh) && factors.SunnyAboveKwh >= 0
            ? factors
            : ForecastFactors.Constants;

    public async Task RunAsync(IAutoPlanService plans, DateTimeOffset now)
    {
        if (!await _running.WaitAsync(0))
        {
            return;
        }

        try
        {
            bool enabledBefore = _enabled;
            await ReadEnabledAsync();
            EnsureLoaded();
            ForecastTuningState state = _state!;
            TimeZoneInfo zone = _timeProvider.LocalTimeZone;
            DateTime local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
            DateOnly today = DateOnly.FromDateTime(local);
            bool changed = enabledBefore != _enabled || Status == null;

            changed |= await RecordTomorrowAsync(plans, state, now, local, today);
            (bool pendingChanged, int measuredNow) = await MeasureFinishedDaysAsync(plans, state, now, local, today, zone);
            changed |= pendingChanged;
            changed |= AdjustOncePerDay(state, today, now, measuredNow);

            if (changed)
            {
                state.Pending.RemoveAll(p => DateOnly.TryParseExact(p.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d)
                    && today.DayNumber - d.DayNumber > PendingDays);
                _store.Save(state);
                Status = BuildStatus(state);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The forecast tuning failed; the factors are left as they were");
        }
        finally
        {
            _running.Release();
        }
    }

    private void EnsureLoaded()
    {
        if (_state != null)
        {
            return;
        }

        ForecastTuningState? loaded = _store.Load();
        _state = loaded ?? new ForecastTuningState();
        _state.Factors = Clean(_state.Factors);
        _state.Target = Clean(_state.Target);
        _state.Days = ForecastTuning.Window(_state.Days);
        Status = BuildStatus(_state);
    }

    private async Task ReadEnabledAsync()
    {
        try
        {
            BatterySettingsDto? battery = (await _settings.GetSettingsAsync())?.Battery;
            bool enabled = battery?.ForecastTuning ?? true;
            bool solarEnabled = battery?.ForecastTuningSolar ?? false;
            bool changed = enabled != _enabled || solarEnabled != _solarEnabled;
            _enabled = enabled;
            _solarEnabled = solarEnabled;
            if (_state != null && changed)
            {
                Status = BuildStatus(_state);
                _logger.LogInformation("Forecast tuning is {State}; solar is {Solar}", enabled ? "on" : "off, so the planner uses its constants",
                    solarEnabled ? "tuned too" : "left as forecast");
            }
        }
        catch (Exception ex)
        {
            // An unreadable setting leaves the last known one (on, to begin with).
            _logger.LogDebug(ex, "Could not read the forecast tuning setting");
        }
    }

    /// <summary>From <see cref="ForecastSnapshots.SnapshotHour"/>, stores tomorrow's raw forecast once.</summary>
    private async Task<bool> RecordTomorrowAsync(IAutoPlanService plans, ForecastTuningState state, DateTimeOffset now, DateTime local, DateOnly today)
    {
        DateOnly tomorrow = today.AddDays(1);
        string key = ForecastSnapshots.DateKey(tomorrow);
        if (local.Hour < ForecastSnapshots.SnapshotHour || state.Handled.Contains(key))
        {
            return false;
        }

        DayForecastRecord? record = await plans.GetRawDayForecastAsync(tomorrow, now);
        if (record == null)
        {
            return false;
        }

        state.Pending.Add(record);
        state.Handled = [.. state.Handled.Append(key).OrderBy(h => h, StringComparer.Ordinal).TakeLast(ForecastTuning.WindowDays + PendingDays)];
        _logger.LogInformation("Kept the raw forecast for {Day}: {Solar:F1} kWh solar, {Use:F1} kWh house use", key, record.Solar.Sum(), record.Use.Sum());
        return true;
    }

    /// <summary>Measures every pending day that has finished and whose last hour the history has had time to receive.</summary>
    private async Task<(bool Changed, int Measured)> MeasureFinishedDaysAsync(IAutoPlanService plans, ForecastTuningState state, DateTimeOffset now, DateTime local,
        DateOnly today, TimeZoneInfo zone)
    {
        bool changed = false;
        int measuredNow = 0;
        bool attempted = false;
        foreach (DayForecastRecord record in state.Pending.OrderBy(p => p.Date, StringComparer.Ordinal).ToList())
        {
            if (!DateOnly.TryParseExact(record.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
            {
                state.Pending.Remove(record);
                changed = true;
                continue;
            }

            // The day must be over, and its last hour pushed to the history (a little after midnight).
            if (day >= today || (day == today.AddDays(-1) && local.Hour < 1))
            {
                continue;
            }

            // The throttle applies to the run, not to each day in it: the first try of a run sets it, the others go with it.
            if (!attempted)
            {
                if (now - _measuredAt < MeasureRetryInterval)
                {
                    break;
                }

                _measuredAt = now;
                attempted = true;
            }

            DayActuals? actuals = await plans.GetDayActualsAsync(day);
            if (actuals == null)
            {
                continue;
            }

            TunedDay? measured = ForecastTuning.Measure(record, actuals.Solar, actuals.Use, actuals.CarMeasured, zone, out string? ignored);
            state.Pending.Remove(record);
            changed = true;
            if (measured == null)
            {
                _logger.LogInformation("The forecast for {Day} is not used for tuning: {Why}", record.Date, ignored);
                continue;
            }

            state.Days = ForecastTuning.Window([.. state.Days, measured]);
            measuredNow++;
            _logger.LogInformation("Measured {Day}: solar forecast {FS:F1} kWh, real {AS:F1}; house use forecast {FU:F1} kWh, real {AU:F1}{Note}",
                record.Date, measured.ForecastSolarKwh, measured.ActualSolarKwh, measured.ForecastUseKwh, measured.ActualUseKwh,
                measured.UseUsable ? string.Empty : " (use not counted: car guessed or a usage boost)");
        }

        return (changed, measuredNow);
    }

    /// <summary>
    /// One adjustment per local day, and only when this run measured a new day, so the factors never move without fresh
    /// evidence and never by more than one step in a day (days measured late all go in before it).
    /// </summary>
    private bool AdjustOncePerDay(ForecastTuningState state, DateOnly today, DateTimeOffset now, int measuredNow)
    {
        string todayKey = ForecastSnapshots.DateKey(today);
        if (measuredNow == 0 || state.LastAdjustedOn == todayKey)
        {
            return false;
        }

        TuningAdjustment adjustment = ForecastTuning.Adjust(state.Factors, state.Days);
        state.LastAdjustedOn = todayKey;
        state.Target = adjustment.Target;
        if (!adjustment.Changed)
        {
            _logger.LogDebug("Forecast tuning: {Reasons}", string.Join("; ", adjustment.Reasons));
            return true;
        }

        state.Factors = adjustment.Next;
        foreach (string reason in adjustment.Reasons)
        {
            _logger.LogInformation("Forecast tuning: {Reason}", reason);
        }

        state.Changes.InsertRange(0, adjustment.Reasons.Select(r => new TuningChangeDto { At = now.UtcDateTime.ToString("O"), Reason = r }));

        state.Changes = [.. state.Changes.Take(ChangesKept)];
        return true;
    }

    /// <summary>
    /// The factors the planner gets. Tuning off: the constants. Solar tuning is a switch of its own and **off by default**: the
    /// replay (CLAUDE.md) shows tuned solar lowers the sunny days' solar and loses more of it (+16 kWh over Mar–Nov), the
    /// direction the owner turned down on 2026-12-01, for about £3 more income. Off, solar stays as forecast.
    /// </summary>
    private ForecastFactors Effective(ForecastTuningState state)
    {
        if (!_enabled)
        {
            return ForecastFactors.Constants;
        }

        ForecastFactors tuned = Clean(state.Factors);
        return _solarEnabled
            ? tuned
            : tuned with { SolarSunny = ForecastFactors.Constants.SolarSunny, SolarDull = ForecastFactors.Constants.SolarDull, SunnyAboveKwh = 0 };
    }

    private ForecastTuningDto BuildStatus(ForecastTuningState state)
    {
        ForecastTuningDto status = ForecastTuning.Status(Effective(state), state.Days, Clean(state.Target), _enabled, state.Changes);
        status.SolarEnabled = _solarEnabled;
        return status;
    }
}
