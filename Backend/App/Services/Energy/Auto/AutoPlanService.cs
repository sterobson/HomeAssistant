using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy.Overrides;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>What the battery controller knows on a pass, for the Auto plan.</summary>
/// <param name="RuleAt">The battery rule in force at a local time: what a slot outside an Auto zone must do.</param>
/// <summary>
/// The owner's quick battery overrides that have not ended, and the level a discharge override goes down to when it names none
/// (the inverter's minimum), for building slots. Slots are fixed by instant, not by wall-clock minute like zones, because an
/// override happens once.
/// </summary>
public record OverridePlan(IReadOnlyList<BatteryOverride> Overrides, double DefaultFloorPercent);

public record AutoPlanRequest(DateTimeOffset Now, double SocPercent, AutoAction? CurrentAction, double FloorPercent,
    IReadOnlyList<PricePoint> Prices, IReadOnlyList<VppEvent> Events, Func<DateTime, SlotRule> RuleAt, bool CarChargingNow,
    double CapacityKwh, double ExportLimitW, double ChargeKw, double DischargeKw,
    IReadOnlyList<PricePoint>? PublishedPrices = null, bool PauseCarForVpp = false, bool CarAbsorbsExport = false,
    double? TargetPercent = null, double? MaxPercent = null);

/// <summary>
/// The 7-day projection (owner, 2026-12-02): the planner run over every half hour from now to the end of the seventh day
/// after today, with the slots it was given (the plan alone does not say which were VPP events).
/// <paramref name="CarKwh"/> is, slot by slot (same order as <paramref name="Slots"/>), the energy the owner's expected car
/// charging adds: already part of each slot's use, so the page can show it apart from the house. Null when no windows
/// were set.
/// <paramref name="DispatchPrices"/> are the stretches priced at a planned smart charge's rate (<see cref="DispatchPriceStretches"/>),
/// published so the page can draw them before the stored prices gain the dip. Null when there are none.
/// </summary>
public record AutoProjection(IReadOnlyList<AutoSlot> Slots, AutoPlan Plan, DateTimeOffset MadeAt, IReadOnlyList<double>? CarKwh = null,
    IReadOnlyList<DispatchPriceDto>? DispatchPrices = null, SunlightFetch? Sunlight = null);

public interface IAutoPlanService
{
    /// <summary>The plan from now, re-made at most once a minute (or at once when <paramref name="force"/>).</summary>
    Task<AutoPlan?> GetPlanAsync(AutoPlanRequest request, bool force);

    /// <summary>The newest plan made, for the battery page.</summary>
    AutoPlan? Latest { get; }

    /// <summary>
    /// The projection to the end of the seventh day after today: what the battery is expected to do from now, by the Auto
    /// plan's own reckoning where there is an Auto zone and by the manual rules where there is not. Re-made at most every
    /// 15 minutes (or at once when <paramref name="force"/>); <paramref name="request"/>'s events must reach its end.
    /// </summary>
    Task<AutoProjection?> GetProjectionAsync(AutoPlanRequest request, bool force);

    /// <summary>The newest projection made.</summary>
    AutoProjection? LatestProjection { get; }

    /// <summary>
    /// A one-off "what if?" projection (owner, 2026-12-02): the same inputs as the live one, from the controller's latest
    /// request, with <paramref name="scenario"/> applied to the slots. Never changes <see cref="Latest"/>,
    /// <see cref="LatestProjection"/> or what the controller does. Refuses (with a reason) while another is being worked out,
    /// too soon after the last, or before the controller has made a request.
    /// </summary>
    Task<ScenarioOutcome> GetScenarioProjectionAsync(ProjectionScenario scenario);

    /// <summary>
    /// The raw forecasts (no factor, no car, no boost) the planner has for the local <paramref name="day"/> from what it
    /// knows now, for <see cref="ForecastTuningService"/> to measure later; null when it has no history to forecast from.
    /// </summary>
    Task<DayForecastRecord?> GetRawDayForecastAsync(DateOnly day, DateTimeOffset now);

    /// <summary>What really happened on a past local day, for the same; null when it could not be read.</summary>
    Task<DayActuals?> GetDayActualsAsync(DateOnly day);

    /// <summary>
    /// The battery as the controller last described it (size, floor, charge and discharge power, export limit), or null before it has made
    /// a request or when that is more than <see cref="AutoPlanService.ScenarioMaxRequestAge"/> old. The tariff what-if replays a past
    /// month against it; it reads this and nothing else.
    /// </summary>
    AutoBattery? CurrentBattery { get; }
}

/// <summary>A past day's real solar and house use per local hour (kWh; null where the history has no reading), use without the car.</summary>
/// <param name="CarMeasured">The car's energy was read from the charger, not guessed from large hours.</param>
public record DayActuals(double?[] Solar, double?[] Use, bool CarMeasured);

/// <summary>A scenario's projection, or why there is none. <paramref name="Retry"/>: asking again shortly is likely to work.</summary>
public record ScenarioOutcome(AutoProjection? Projection, string? Error, bool Retry = false);

/// <summary>
/// Builds the Auto zone's plan each pass (owner, 2026-12-01): slots every half hour from now to the end of tomorrow,
/// each with its prices, forecast solar and use, any VPP event, any car charging Octopus has planned, and the battery
/// rule that applies outside the Auto zone; then <see cref="AutoPlanner"/> chooses. The past week of solar and use
/// is read hourly from the stored energy history, and the sunlight forecast hourly from Open-Meteo, so the plan follows
/// the weather through the day.
///
/// The car is not forecast: its charging is Octopus's to plan, and unpredictable from history. What Octopus has planned
/// (the intelligent dispatching sensor's <c>planned_dispatches</c>) is known, though: those slots are billed at the
/// cheap rate, so the battery may charge in them, and never discharges into the car. The 7-day projection (never the plan
/// the controller follows) also adds the owner's expected car charging windows, see <see cref="BuildSlotsWithCar"/>.
/// </summary>
internal class AutoPlanService : IAutoPlanService
{
    /// <summary>Volts, to turn the charger's current into power.</summary>
    private const double ChargerVolts = 230;

    /// <summary>Without a charger reading, an hour over this is taken to be the car (as in the backtest).</summary>
    private const double CarHourKwh = 3;

    /// <summary>The Auto plan runs to the end of tomorrow.</summary>
    internal const int PlanDays = 2;

    /// <summary>
    /// A planned dispatch counts as cheap (the whole house at the cheap rate) only once it has started or starts within this of now
    /// (owner, 2026-12-04). Octopus re-plans its dispatches at about :28 and :58, so one further away is a promise it often breaks.
    /// </summary>
    internal static readonly TimeSpan DispatchCheapLead = TimeSpan.FromMinutes(30);

    /// <summary>The projection runs to the end of the seventh day after today: today and 7 more.</summary>
    internal const int ProjectionDays = 8;

    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProjectionInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan HistoryInterval = TimeSpan.FromHours(1);

    /// <summary>A scenario may start no sooner than this after the last (planning 7 days takes about a second).</summary>
    internal static readonly TimeSpan ScenarioMinInterval = TimeSpan.FromSeconds(3);

    /// <summary>A scenario plans from the controller's latest request, which must be no older than this.</summary>
    internal static readonly TimeSpan ScenarioMaxRequestAge = TimeSpan.FromMinutes(30);

    private readonly ISunlightForecast _sunlight;
    private readonly IEnergyHistoryApiClient _history;
    private readonly HistoryService _recorder;
    private readonly IHaContext _ha;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AutoPlanService> _logger;
    private readonly IForecastTuning? _tuning;
    private readonly IPowerDownExport? _powerDowns;
    private readonly IHappyHours? _happyHours;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private Dictionary<DateOnly, double?[]> _pastSolar = [];
    private Dictionary<DateOnly, double?[]> _pastUse = [];
    private Dictionary<DateTime, double> _todaySolar = [];
    private DateTimeOffset _historyReadAt = DateTimeOffset.MinValue;
    private DateTimeOffset _plannedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _projectedAt = DateTimeOffset.MinValue;

    // The sunlight read the last slots were built from, kept with the day's prediction. Written and read under the lock.
    private SunlightFetch? _slotSunlight;

    // The newest request the controller made for the projection, which a "what if?" re-plans from. Kept apart from the
    // live projection's own fields so a scenario can never disturb them.
    private AutoPlanRequest? _lastProjectionRequest;
    private readonly SemaphoreSlim _scenarioGate = new(1, 1);
    private DateTimeOffset _scenarioAt = DateTimeOffset.MinValue;

    public AutoPlan? Latest { get; private set; }

    public AutoProjection? LatestProjection { get; private set; }

    public AutoBattery? CurrentBattery
    {
        get
        {
            AutoPlanRequest? request = _lastProjectionRequest;
            return request == null || _timeProvider.GetUtcNow() - request.Now > ScenarioMaxRequestAge ? null : BatteryFor(request, ForecastFactors.Constants);
        }
    }

    public AutoPlanService(ISunlightForecast sunlight, IEnergyHistoryApiClient history, HistoryService recorder, IHaContext ha,
        IDeviceSettingsPersistenceService settings, WebSynchronisationConfiguration configuration, TimeProvider timeProvider,
        ILogger<AutoPlanService> logger, IForecastTuning? tuning = null, IPowerDownExport? powerDowns = null, IHappyHours? happyHours = null)
    {
        _powerDowns = powerDowns;
        _happyHours = happyHours;
        _tuning = tuning;
        _sunlight = sunlight;
        _history = history;
        _recorder = recorder;
        _ha = ha;
        _settings = settings;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<AutoPlan?> GetPlanAsync(AutoPlanRequest request, bool force)
    {
        if (!force && Latest != null && request.Now - _plannedAt < MinInterval)
        {
            return Latest;
        }

        await _lock.WaitAsync();
        try
        {
            (List<AutoSlot> slots, _, TimeZoneInfo zone, ForecastFactors factors, _) = await BuildSlotsAsync(request, PlanDays, includeExpectedCar: false);
            if (slots.Count == 0)
            {
                return null;
            }

            AutoPlan plan = await PlanOnLargeStackAsync(slots, BatteryFor(request, factors), request.CapacityKwh * request.SocPercent / 100, request.CurrentAction, zone);
            Latest = plan;
            _plannedAt = request.Now;
            return plan;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not make the Auto battery plan");
            return Latest;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<ScenarioOutcome> GetScenarioProjectionAsync(ProjectionScenario scenario)
    {
        if (!await _scenarioGate.WaitAsync(0))
        {
            return new ScenarioOutcome(null, "Another what-if is still being worked out", Retry: true);
        }

        try
        {
            AutoPlanRequest? request = _lastProjectionRequest;
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (request == null || now - request.Now > ScenarioMaxRequestAge)
            {
                return new ScenarioOutcome(null, "The battery controller has not made its forecast recently");
            }

            if (now - _scenarioAt < ScenarioMinInterval)
            {
                return new ScenarioOutcome(null, "Too soon after the last what-if", Retry: true);
            }

            _scenarioAt = now;

            // The lock only guards reading the history and building the slots (it is shared with the plan the battery is
            // controlled by); the planning itself, the long part, runs outside it.
            List<AutoSlot> slots;
            List<double>? carKwh;
            TimeZoneInfo zone;
            ForecastFactors factors;
            await _lock.WaitAsync();
            try
            {
                // The owner's expected car charging is in, as in the live projection.
                (slots, carKwh, zone, factors, _) = await BuildSlotsAsync(request, ProjectionDays, includeExpectedCar: true);
            }
            finally
            {
                _lock.Release();
            }

            if (slots.Count == 0)
            {
                return new ScenarioOutcome(null, "There is nothing to plan from yet");
            }

            List<AutoSlot> scaled = scenario.Apply(slots, carKwh, factors.Use);
            AutoPlan plan = await PlanOnLargeStackAsync(scaled, scenario.Apply(BatteryFor(request, factors)), request.CapacityKwh * request.SocPercent / 100,
                scenario.StartingAction(request.CurrentAction), zone);
            return new ScenarioOutcome(new AutoProjection(scaled, scenario.Relabel(plan), now, carKwh), null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not make the what-if battery projection");
            return new ScenarioOutcome(null, "The app could not work that out");
        }
        finally
        {
            _scenarioGate.Release();
        }
    }

    public async Task<AutoProjection?> GetProjectionAsync(AutoPlanRequest request, bool force)
    {
        _lastProjectionRequest = request;
        if (!force && LatestProjection != null && request.Now - _projectedAt < ProjectionInterval)
        {
            return LatestProjection;
        }

        await _lock.WaitAsync();
        try
        {
            if (!force && LatestProjection != null && request.Now - _projectedAt < ProjectionInterval)
            {
                return LatestProjection;
            }

            // Whether or not it works, not again before the next interval: a failing forecast must not be retried on
            // every battery reading.
            _projectedAt = request.Now;
            (List<AutoSlot> slots, List<double>? carKwh, TimeZoneInfo zone, ForecastFactors factors, List<DispatchPriceDto> dispatchPrices) =
                await BuildSlotsAsync(request, ProjectionDays, includeExpectedCar: true);
            if (slots.Count == 0)
            {
                return LatestProjection;
            }

            AutoPlan plan = await PlanOnLargeStackAsync(slots, BatteryFor(request, factors), request.CapacityKwh * request.SocPercent / 100, request.CurrentAction, zone);
            LatestProjection = new AutoProjection(slots, plan, request.Now, carKwh, dispatchPrices.Count > 0 ? dispatchPrices : null, _slotSunlight);
            return LatestProjection;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not make the battery projection");
            return LatestProjection;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The battery for the planner. Its load margin is the use factor (tuned, or <see cref="AutoPlanner.LoadMargin"/>); solar is scaled per day when the slots are built, so its margin stays 1.</summary>
    private static AutoBattery BatteryFor(AutoPlanRequest request, ForecastFactors factors) =>
        new(request.CapacityKwh, request.CapacityKwh * request.FloorPercent / 100, request.ChargeKw, request.DischargeKw, request.ExportLimitW / 1000,
            SolarMargin: 1, LoadMargin: factors.Use,
            TargetKwh: request.TargetPercent is { } target && target > request.FloorPercent ? request.CapacityKwh * target / 100 : 0,
            LimitThinTopUps: AutoPlanner.LimitThinTopUps,
            MaxKwh: request.MaxPercent is { } max ? request.CapacityKwh * max / 100 : 0);

    /// <summary>
    /// The factors to plan with now: the tuned ones, or the constants when tuning is off, unreadable or has too little to go
    /// on. Never throws, so a fault in the tuning can only ever mean the old behaviour.
    /// </summary>
    private async Task<ForecastFactors> CurrentFactorsAsync()
    {
        if (_tuning == null)
        {
            return ForecastFactors.Constants;
        }

        try
        {
            return await _tuning.GetFactorsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the forecast tuning; planning with the constants");
            return ForecastFactors.Constants;
        }
    }

    /// <summary>Reads what the forecasts need (the history hourly, the sunlight as cached) and builds the slots to the horizon. Call under the lock.</summary>
    private async Task<(List<AutoSlot> Slots, List<double>? CarKwh, TimeZoneInfo Zone, ForecastFactors Factors, List<DispatchPriceDto> DispatchPrices)> BuildSlotsAsync(AutoPlanRequest request, int days, bool includeExpectedCar)
    {
        TimeZoneInfo zone = _timeProvider.LocalTimeZone;

        // No prices is no plan. PriceAt answers (0, 0) for an empty list, which would plan against power that is free all day
        // and charge the battery from the grid. Prices are empty while Octopus's rates are not known (a cold start whose
        // fetch failed, and since 2026-12-03 a day with only one side's rates), and the controller asks again within minutes.
        if (request.Prices.Count == 0)
        {
            return ([], null, zone, ForecastFactors.Constants, []);
        }

        if (request.Now - _historyReadAt >= HistoryInterval)
        {
            await ReadHistoryAsync(request.Now, zone);
        }

        IReadOnlyDictionary<DateTime, double>? sunlightUtc = await _sunlight.GetAsync(CancellationToken.None);
        Dictionary<DateTime, double> sunlight = sunlightUtc?.ToDictionary(kv => TimeZoneInfo.ConvertTimeFromUtc(kv.Key, zone), kv => kv.Value) ?? [];
        _slotSunlight = sunlightUtc == null ? null : _sunlight.LastFetch;

        // Only the projection looks at when the owner expects the car to charge: the plan the controller follows is left as it was.
        IReadOnlyList<ExpectedCarChargeDto>? expectedCar = includeExpectedCar ? await ReadExpectedCarChargingAsync() : null;

        // The owner's usage boosts (2026-12-02) go into both: they are known extra use, so the plan the controller follows
        // and the projection alike plan around them.
        List<UsageBoost> boosts = await ReadUsageBoostsAsync(request.Now);
        OverridePlan overrides = await ReadOverridesAsync(request.Now);
        ForecastFactors factors = await CurrentFactorsAsync();
        List<(DateTimeOffset, DateTimeOffset)> dispatches = ReadPlannedDispatches();
        PowerDownPlan powerDowns = _powerDowns == null ? PowerDownPlan.None : await _powerDowns.GetPlanAsync(request.Now);
        (List<AutoSlot> slots, List<double> carKwh) = BuildSlotsWithCar(request, zone, days, _pastSolar, _pastUse, _todaySolar, sunlight,
            dispatches, expectedCar, boosts, overrides, factors, powerDowns, _happyHours?.Booked, _happyHours?.PowerUps);
        return (slots, expectedCar is { Count: > 0 } ? carKwh : null, zone, factors, DispatchPriceStretches.From(request, zone, slots, dispatches));
    }

    public async Task<DayForecastRecord?> GetRawDayForecastAsync(DateOnly day, DateTimeOffset now)
    {
        await _lock.WaitAsync();
        try
        {
            TimeZoneInfo zone = _timeProvider.LocalTimeZone;
            if (now - _historyReadAt >= HistoryInterval)
            {
                await ReadHistoryAsync(now, zone);
            }

            if (_pastSolar.Count == 0 || _pastUse.Count == 0)
            {
                return null;
            }

            IReadOnlyDictionary<DateTime, double>? sunlightUtc = await _sunlight.GetAsync(CancellationToken.None);
            Dictionary<DateTime, double> sunlight = sunlightUtc?.ToDictionary(kv => TimeZoneInfo.ConvertTimeFromUtc(kv.Key, zone), kv => kv.Value) ?? [];
            DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            List<DateTime> hours = [.. Enumerable.Range(0, 24).Select(h => day.ToDateTime(new TimeOnly(h, 0)))];
            Dictionary<DateTime, double> solar = SolarForecaster.Forecast(today, _pastSolar, sunlight, hours, _todaySolar);
            Dictionary<DateTime, double> load = LoadForecaster.Forecast(today, _pastUse, hours);

            DateTimeOffset dayStart = new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);
            DateTimeOffset dayEnd = new(TimeZoneInfo.ConvertTimeToUtc(day.AddDays(1).ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);
            List<UsageBoost> boosts = await ReadUsageBoostsAsync(now);
            return new DayForecastRecord
            {
                Date = ForecastSnapshots.DateKey(day),
                MadeAt = now.UtcDateTime.ToString("O"),
                Solar = [.. hours.Select(h => solar.GetValueOrDefault(h))],
                Use = [.. hours.Select(h => load.GetValueOrDefault(h, LoadForecaster.DefaultKwhPerHour))],
                HadUsageBoost = UsageBoosts.KwhBetween(boosts, dayStart, dayEnd) > 0,
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not work out the raw forecast for {Day}", day);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DayActuals?> GetDayActualsAsync(DateOnly day)
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            return null;
        }

        try
        {
            Dictionary<DateTime, double>? car = await ReadCarKwhAsync(day, day, _timeProvider.LocalTimeZone);
            List<EnergyHistoryPointLike>? points = (await _history.GetDayAsync(_configuration.HouseId, day.ToString("yyyy-MM-dd")))
                ?.Select(p => new EnergyHistoryPointLike(p.Hour, p.SolarKwh, p.HouseKwh)).ToList();
            if (points == null)
            {
                return null;
            }

            (double?[] solar, double?[] use) = HourlyOf(points, day, car);
            return new DayActuals(solar, use, car != null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read what happened on {Day}", day);
            return null;
        }
    }

    /// <summary>
    /// One local day's solar and use per hour from its energy-history points, use without the car: its energy read from the
    /// charger when <paramref name="car"/> is known, otherwise an hour over <see cref="CarHourKwh"/> is taken to be the car and
    /// replaced by the usual hour. Hours with no point stay null.
    /// </summary>
    private static (double?[] Solar, double?[] Use) HourlyOf(IEnumerable<EnergyHistoryPointLike> points, DateOnly day, Dictionary<DateTime, double>? car)
    {
        double?[] s = new double?[24];
        double?[] u = new double?[24];
        foreach (EnergyHistoryPointLike p in points.Where(p => p.Hour is >= 0 and < 24))
        {
            s[p.Hour] = p.Solar;
            DateTime hour = day.ToDateTime(new TimeOnly(p.Hour, 0));
            u[p.Hour] = car != null
                ? Math.Max(0, p.House - car.GetValueOrDefault(hour))
                : (p.House > CarHourKwh ? LoadForecaster.DefaultKwhPerHour : p.House);
        }

        return (s, u);
    }

    /// <summary>The owner's usage boosts that have not ended, from the device settings; none when unset or unreadable.</summary>
    private async Task<List<UsageBoost>> ReadUsageBoostsAsync(DateTimeOffset now)
    {
        try
        {
            return UsageBoosts.Current((await _settings.GetSettingsAsync())?.Battery?.UsageBoosts, now);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the usage boosts; the plan leaves them out");
            return [];
        }
    }

    /// <summary>The owner's quick battery overrides that have not ended, from the device settings; none when unset or unreadable.</summary>
    private async Task<OverridePlan> ReadOverridesAsync(DateTimeOffset now)
    {
        try
        {
            BatterySettingsDto? battery = (await _settings.GetSettingsAsync())?.Battery;
            return new OverridePlan(BatteryOverrides.Current(battery?.UsageBoosts, now), battery?.MinDischargePercent ?? BatteryControlService.VppDefaultFloorPercent);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the battery overrides; the plan leaves them out");
            return new OverridePlan([], BatteryControlService.VppDefaultFloorPercent);
        }
    }

    /// <summary>The owner's expected car charging windows from the device settings; none when unset or unreadable.</summary>
    private async Task<IReadOnlyList<ExpectedCarChargeDto>?> ReadExpectedCarChargingAsync()
    {
        try
        {
            return (await _settings.GetSettingsAsync())?.CarCharger?.ExpectedCharging;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the expected car charging; the projection leaves the car out");
            return null;
        }
    }

    /// <summary>
    /// The planner's dynamic programme keeps one small <c>stackalloc</c> per slot and charge level, and C# frees them only
    /// when the method returns: about 3 MB for a 7-day projection of a 20 kWh battery, and ~0.8 MB for the 2-day plan,
    /// against the 1 MB (or on Alpine 1.5 MB) of a thread-pool thread. A stack overflow can't be caught and would stop
    /// the whole app, so it runs on a thread with a stack of its own.
    /// </summary>
    internal static Task<AutoPlan> PlanOnLargeStackAsync(IReadOnlyList<AutoSlot> slots, AutoBattery battery, double socKwh, AutoAction? current,
        TimeZoneInfo zone)
    {
        TaskCompletionSource<AutoPlan> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            try
            {
                done.SetResult(AutoPlanner.Plan(slots, battery, socKwh, current, zone));
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        }, 128 * 1024 * 1024)
        {
            IsBackground = true,
            Name = "Battery planner",
        };
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// Half-hour slots from <paramref name="request"/>'s time to the end of the local day <paramref name="days"/> - 1 days
    /// after today, each with its prices, forecast solar and use, any VPP export event, any car charging Octopus has
    /// planned, and the battery rule that applies there. Pure.
    /// </summary>
    internal static List<AutoSlot> BuildSlots(AutoPlanRequest request, TimeZoneInfo zone, int days,
        IReadOnlyDictionary<DateOnly, double?[]> pastSolar, IReadOnlyDictionary<DateOnly, double?[]> pastUse,
        IReadOnlyDictionary<DateTime, double> todaySolar, IReadOnlyDictionary<DateTime, double> sunlight,
        IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> dispatches, IReadOnlyList<ExpectedCarChargeDto>? expectedCar = null,
        IReadOnlyList<UsageBoost>? boosts = null, OverridePlan? overrides = null, ForecastFactors? factors = null) =>
        BuildSlotsWithCar(request, zone, days, pastSolar, pastUse, todaySolar, sunlight, dispatches, expectedCar, boosts, overrides, factors).Slots;

    /// <summary>
    /// <see cref="BuildSlots"/>, and with it the energy (kWh) the owner's <paramref name="expectedCar"/> windows add in each
    /// slot, in the same order. Each such slot has the car's energy added to its use (the planner multiplies use by
    /// <see cref="AutoPlanner.LoadMargin"/>, so it is divided by that first and the planned use holds exactly the car's
    /// energy) and is marked as car charging, so the battery is held rather than discharged into the car, as the live
    /// controller does. It is priced as the slot is, unlike a dispatch, which Octopus bills at the cheap rate wherever it
    /// falls: the owner's windows are expected to sit in the cheap window. Where a real dispatch or a charge already
    /// running covers a slot, that supplies the car flag and (for a dispatch) the cheap price, but no energy: the dispatch
    /// adds none to the use, so the window still supplies the kWh, once, and the same charge is never counted twice. (A
    /// dispatch outside every window still adds no car energy, as before.)
    ///
    /// The owner's <paramref name="boosts"/> (usage boosts, 2026-12-02) add their energy to the use of the slots they cover,
    /// spread evenly over the time, the same way (divided by the margin first, and recorded in <see cref="AutoSlot.BoostKwh"/>).
    /// A slot's share is the boost's share of the time they overlap, so a boost already part way through adds only what is
    /// left of it from now, and one that has ended adds nothing. Unlike the car they are no reason to hold the battery.
    /// </summary>
    internal static (List<AutoSlot> Slots, List<double> CarKwh) BuildSlotsWithCar(AutoPlanRequest request, TimeZoneInfo zone, int days,
        IReadOnlyDictionary<DateOnly, double?[]> pastSolar, IReadOnlyDictionary<DateOnly, double?[]> pastUse,
        IReadOnlyDictionary<DateTime, double> todaySolar, IReadOnlyDictionary<DateTime, double> sunlight,
        IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> dispatches, IReadOnlyList<ExpectedCarChargeDto>? expectedCar,
        IReadOnlyList<UsageBoost>? boosts = null, OverridePlan? overrides = null, ForecastFactors? factors = null,
        PowerDownPlan? powerDowns = null, IReadOnlyList<HappyHourWindow>? happyHours = null, IReadOnlyList<PowerUpWindow>? powerUps = null)
    {
        // The planner multiplies use by its margin, which is the use factor; the car's and a boost's energy are divided by the same
        // number first so they come back exactly. Solar is scaled here, per day, by how sunny that day is forecast to be.
        double loadMargin = factors?.Use ?? AutoPlanner.LoadMargin;
        DateTime localNow = TimeZoneInfo.ConvertTime(request.Now, zone).DateTime;
        DateOnly today = DateOnly.FromDateTime(localNow);
        DateTime localEnd = localNow.Date.AddDays(days);
        DateTimeOffset end = new(TimeZoneInfo.ConvertTimeToUtc(localEnd, zone), TimeSpan.Zero);

        // Each hour from the start of today to the end, forecast once.
        List<DateTime> hours = [];
        for (DateTime h = localNow.Date; h < localEnd; h = h.AddHours(1))
        {
            hours.Add(h);
        }

        Dictionary<DateTime, double> solar = SolarForecaster.Forecast(today, pastSolar, sunlight, hours, todaySolar);
        Dictionary<DateTime, double> load = LoadForecaster.Forecast(today, pastUse, hours);
        Dictionary<DateOnly, double> rawSolarByDay = solar.GroupBy(kv => DateOnly.FromDateTime(kv.Key)).ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value));
        List<PricePoint> prices = [.. request.Prices.OrderBy(p => p.At)];
        List<PricePoint>? published = request.PublishedPrices == null ? null : [.. request.PublishedPrices.OrderBy(p => p.At)];
        double cheapest = prices.Count > 0 ? prices.Min(p => p.ImportPence) : 0;

        List<ExpectedCarCharging.Session> sessions = ExpectedCarCharging.Expand(expectedCar, zone, request.Now, end);
        DateTimeOffset absorbsUntil = new(TimeZoneInfo.ConvertTimeToUtc(localNow.Date.AddDays(PlanDays), zone), TimeSpan.Zero);

        List<AutoSlot> slots = [];
        List<double> carKwhBySlot = [];
        DateTimeOffset start = request.Now;
        while (start < end)
        {
            DateTimeOffset boundary = new(start.Year, start.Month, start.Day, start.Hour, start.Minute >= 30 ? 30 : 0, 0, TimeSpan.Zero);
            DateTimeOffset next = boundary.AddMinutes(30);

            // The owner's overrides start and end at any minute, so a slot is cut where one does: its rule is then exact for the
            // whole slot, and a cancelled or finished override never leaves up to half an hour of planning behind.
            DateTimeOffset? cut = BatteryOverrides.NextBoundaryAfter(overrides?.Overrides, start);
            if (cut.HasValue && cut.Value < next)
            {
                next = cut.Value;
            }

            double slotHours = (next - start).TotalHours;
            DateTime localStart = TimeZoneInfo.ConvertTime(start, zone).DateTime;
            DateTime hourKey = new(localStart.Year, localStart.Month, localStart.Day, localStart.Hour, 0, 0);

            (double import, double export) = PriceAt(prices, start, zone, published);
            bool dispatch = dispatches.Any(d => d.Start < next && d.End > start);
            bool car = (slots.Count == 0 && request.CarChargingNow) || dispatch;

            // Octopus bills the whole house at the cheap rate during a dispatch, but only a dispatch that is under way or about to start
            // counts as cheap (owner, 2026-12-04): Octopus re-plans its dispatches every half hour and moved nearly every daytime window it
            // announced that day, so the plan must not empty the battery now to buy back in a window hours away. The car flag, and so the
            // battery's hold, stays for every planned dispatch slot. A charge merely running (Super Eco following surplus, the owner's own
            // start) is not a dispatch and is billed at the slot's own price; if the live rate is already the cheap one, PriceAt has it.
            if (dispatches.Any(d => d.Start < next && d.End > start && d.Start <= request.Now + DispatchCheapLead))
            {
                import = Math.Min(import, cheapest);
            }

            // The owner's expected charging. A dispatch or a running charge only says the car is charging (and, for a dispatch, at
            // the cheap rate): it adds no energy of its own, so the window still supplies the kWh, once, in a slot they cover.
            double expectedKwh = sessions.Sum(s => s.KwhBetween(start, next));
            double slotLoad = load.GetValueOrDefault(hourKey, LoadForecaster.DefaultKwhPerHour) * slotHours;
            if (expectedKwh > 0)
            {
                car = true;
                slotLoad += expectedKwh / loadMargin;
            }

            // The owner's usage boosts: their share of this slot, and how big the boost is, for the reasons.
            double boostKwh = UsageBoosts.KwhBetween(boosts, start, next);
            double boostTotalKwh = boostKwh > 0 ? UsageBoosts.TotalKwhOfThoseBetween(boosts, start, next) : 0;
            slotLoad += boostKwh / loadMargin;

            // A tuned solar factor depends on how sunny the slot's day is forecast to be.
            double solarFactor = factors == null ? 1 : factors.SolarFor(rawSolarByDay.GetValueOrDefault(DateOnly.FromDateTime(localStart)));

            bool vpp = request.Events.Any(e => e.Direction == VppEventDirection.Export && !e.OptedOut && e.Start < next && e.End > start);

            // The owner's quick overrides fix the slot's rule by instant, over whatever the zones say. An override that holds, charges
            // or forbids export means a VPP export event does not happen in the slot (so it earns nothing and the page does not call it
            // one); a discharge override still exports into the event.
            SlotRule rule = request.RuleAt(localStart);
            if (overrides is { Overrides.Count: > 0 })
            {
                BatteryOverrideEffect effect = BatteryOverrides.At(overrides.Overrides, start);
                SlotRule? overridden = BatteryOverrides.RuleFor(effect, rule, request.CapacityKwh, overrides.DefaultFloorPercent, zone, start);
                if (overridden != null)
                {
                    rule = overridden;
                    if (effect.Mode is { Kind: BatteryOverrideKind.Hold or BatteryOverrideKind.Charge } || effect.NoExport != null)
                    {
                        vpp = false;
                    }
                }
            }

            // The app pauses the car's charging for the length of an export event (owner, 2026-12-03), so there the car is not charging:
            // the battery may export, and the expected-charging energy is not drawn (it comes later, which the plan does not model).
            // The price stays the dispatch's cheap one: Octopus bills a dispatch window at the cheap rate whether or not the car draws.
            bool carPaused = vpp && car && request.PauseCarForVpp;
            if (carPaused)
            {
                car = false;
                slotLoad -= expectedKwh / loadMargin;
                expectedKwh = 0;
            }

            // A charger that follows surplus takes a forced export into the car, for as long as the plan runs (the plugged-in state is read
            // live each pass and is unknown beyond tomorrow, so the 7-day projection plans as normal after that).
            bool absorbs = request.CarAbsorbsExport && start < absorbsUntil;

            // A joined Power Down, and the export trim at times of day that have had one. Neither over a VPP export event, even one an
            // override has taken out of the plan: the event comes first, and the live limit is full then too.
            PowerDownWindow? powerDown = powerDowns?.JoinedBetween(start, next, request.Events);
            double exportTrimKw = powerDowns?.TrimKwBetween(start, next, zone, request.Events) ?? 0;

            double freeImportKwh = happyHours == null
                ? 0
                : HappyHours.FreeImportKwh(happyHours, start, next, request.Events, powerDown != null);
            PowerUpWindow? powerUp = powerUps == null
                ? null
                : HappyHours.PowerUpAt(powerUps, start, next, request.Events, powerDown != null, freeImportKwh);

            slots.Add(new AutoSlot(start, slotHours, import, export,
                solar.GetValueOrDefault(hourKey) * solarFactor * slotHours, slotLoad,
                vpp, car, rule, boostKwh, boostTotalKwh, CarPaused: carPaused, OctopusDispatch: dispatch, CarAbsorbsExport: absorbs,
                ExportTrimKw: exportTrimKw, PowerDown: powerDown, FreeImportKwh: freeImportKwh, PowerUp: powerUp,
                BoostParts: boostKwh > 0 ? UsageBoosts.PartsBetween(boosts, start, next) : null));
            carKwhBySlot.Add(expectedKwh);
            start = next;
        }

        if (AutoPlanner.MorningSelfUse)
        {
            // The best each hour has done on the recorded days: what says when the sun is up, whatever the forecast says.
            return ([.. AutoPlanner.WithMorningSelfUse(slots, hour => pastSolar.Values.Select(day => day[hour] ?? 0).DefaultIfEmpty(0).Max(), zone)], carKwhBySlot);
        }

        return (slots, carKwhBySlot);
    }

    /// <summary>
    /// The prices at an instant. Past the last known day, the same local time on that day (Intelligent Octopus Go repeats
    /// daily), however far past: the 7-day projection needs days a week beyond the rates Octopus has published.
    /// <para>
    /// <paramref name="published"/> (ordered, null when nothing is overridden) is Octopus's own rates for the same days as
    /// <paramref name="ordered"/>, which also holds any live override (a smart-charge dispatch the sensor switched to). A day
    /// past the last known one repeats the published pattern only: an override is a one-off, and while tomorrow's rates are not
    /// out, today is the last day known and would otherwise hand its dispatch's half hours to every day after.
    /// </para>
    /// </summary>
    internal static (double Import, double Export) PriceAt(IReadOnlyList<PricePoint> ordered, DateTimeOffset at, TimeZoneInfo zone,
        IReadOnlyList<PricePoint>? published = null)
    {
        if (ordered.Count == 0)
        {
            return (0, 0);
        }

        DateOnly lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(ordered[^1].At, zone).DateTime);
        DateTime local = TimeZoneInfo.ConvertTime(at, zone).DateTime;
        int daysPast = DateOnly.FromDateTime(local).DayNumber - lastDay.DayNumber;
        if (daysPast > 0)
        {
            // Back by whole local days, so a clock change in between does not shift the cheap window by an hour.
            DateTime shifted = local.AddDays(-daysPast);
            if (zone.IsInvalidTime(shifted))
            {
                shifted = shifted.AddHours(1);
            }

            at = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(shifted, zone), TimeSpan.Zero);

            if (published is { Count: > 0 })
            {
                ordered = published;
            }
        }

        PricePoint? point = null;
        foreach (PricePoint p in ordered)
        {
            if (p.At > at)
            {
                break;
            }

            point = p;
        }

        point ??= ordered[0];
        return (point.ImportPence, point.ExportPence);
    }

    /// <summary>Octopus's planned car-charging windows, from any intelligent dispatching sensor that is available.</summary>
    private List<(DateTimeOffset, DateTimeOffset)> ReadPlannedDispatches() =>
        [.. OctopusDispatches.ReadPlanned(_ha, _logger).Select(w => (w.Start, w.End))];

    /// <summary>The past 8 days' solar and use per local hour from the stored energy history, use without the car.</summary>
    private async Task ReadHistoryAsync(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (string.IsNullOrEmpty(_configuration.HouseId))
        {
            return;
        }

        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        Dictionary<DateOnly, double?[]> solar = [];
        Dictionary<DateOnly, double?[]> use = [];
        Dictionary<DateTime, double> todaySolar = [];
        Dictionary<DateTime, double>? car = await ReadCarKwhAsync(today.AddDays(-8), today, zone);

        for (int k = 0; k <= 8; k++)
        {
            DateOnly day = today.AddDays(-k);
            List<EnergyHistoryPointLike>? points = (await _history.GetDayAsync(_configuration.HouseId, day.ToString("yyyy-MM-dd")))
                ?.Select(p => new EnergyHistoryPointLike(p.Hour, p.SolarKwh, p.HouseKwh)).ToList();
            if (points == null)
            {
                continue;
            }

            (double?[] s, double?[] u) = HourlyOf(points, day, car);
            if (k == 0)
            {
                foreach (EnergyHistoryPointLike p in points.Where(p => p.Hour is >= 0 and < 24))
                {
                    todaySolar[day.ToDateTime(new TimeOnly(p.Hour, 0))] = p.Solar;
                }
            }

            if (k > 0)
            {
                solar[day] = s;
                use[day] = u;
            }
        }

        _pastSolar = solar;
        _pastUse = use;
        _todaySolar = todaySolar;
        _historyReadAt = now;
    }

    private readonly record struct EnergyHistoryPointLike(int Hour, double Solar, double House);

    /// <summary>
    /// The car charger's energy per local hour, from its current in the recorder (which keeps ~10 days). Null when
    /// there is no charger or its history can't be read, and the car is then guessed from large hours.
    /// </summary>
    private async Task<Dictionary<DateTime, double>?> ReadCarKwhAsync(DateOnly from, DateOnly to, TimeZoneInfo zone)
    {
        Dictionary<DateTime, double> result = [];
        try
        {
            DeviceSettingsDto? settings = await _settings.GetSettingsAsync();
            string? sensor = settings?.CarCharger?.ChargerCurrentSensorId;
            if (string.IsNullOrEmpty(sensor))
            {
                return null;
            }

            DateTime fromUtc = TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue), zone);
            DateTime toUtc = TimeZoneInfo.ConvertTimeToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
            IReadOnlyList<NumericHistoryEntry> amps = await _recorder.GetEntityNumericHistory(sensor, fromUtc, toUtc);
            List<NumericHistoryEntry> watts = [.. amps.Select(e => new NumericHistoryEntry { LastChanged = e.LastChanged, State = e.State * ChargerVolts })];
            for (DateTime hourUtc = fromUtc; hourUtc < toUtc; hourUtc = hourUtc.AddHours(1))
            {
                double kwh = EnergyHistoryPushService.IntegrateToKwh(watts, hourUtc, hourUtc.AddHours(1));
                if (kwh > 0.01)
                {
                    result[TimeZoneInfo.ConvertTimeFromUtc(hourUtc, zone)] = kwh;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the car charger's history; the car is guessed from large hours instead");
            return null;
        }

        return result;
    }
}
