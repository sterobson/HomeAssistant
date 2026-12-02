using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Auto;

/// <summary>What the battery controller knows on a pass, for the Auto plan.</summary>
/// <param name="RuleAt">The battery rule in force at a local time: what a slot outside an Auto zone must do.</param>
public record AutoPlanRequest(DateTimeOffset Now, double SocPercent, AutoAction? CurrentAction, double FloorPercent,
    IReadOnlyList<PricePoint> Prices, IReadOnlyList<VppEvent> Events, Func<DateTime, SlotRule> RuleAt, bool CarChargingNow,
    double CapacityKwh, double ExportLimitW, double ChargeKw, double DischargeKw);

public interface IAutoPlanService
{
    /// <summary>The plan from now, re-made at most once a minute (or at once when <paramref name="force"/>).</summary>
    Task<AutoPlan?> GetPlanAsync(AutoPlanRequest request, bool force);

    /// <summary>The newest plan made, for the battery page.</summary>
    AutoPlan? Latest { get; }
}

/// <summary>
/// Builds the Auto zone's plan each pass (owner, 2026-12-01): slots every half hour from now to the end of tomorrow,
/// each with its prices, forecast solar and use, any VPP event, any car charging Octopus has planned, and the battery
/// rule that applies outside the Auto zone; then <see cref="AutoPlanner"/> chooses. The past week of solar and use
/// is read hourly from the stored energy history, and the sunlight forecast hourly from Open-Meteo, so the plan follows
/// the weather through the day.
///
/// The car is not forecast: its charging is Octopus's to plan, and unpredictable from history. What Octopus has planned
/// (the intelligent dispatching sensor's <c>planned_dispatches</c>) is known, though: those slots are billed at the
/// cheap rate, so the battery may charge in them, and never discharges into the car.
/// </summary>
internal class AutoPlanService : IAutoPlanService
{
    /// <summary>Volts, to turn the charger's current into power.</summary>
    private const double ChargerVolts = 230;

    /// <summary>Without a charger reading, an hour over this is taken to be the car (as in the backtest).</summary>
    private const double CarHourKwh = 3;

    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan HistoryInterval = TimeSpan.FromHours(1);

    private readonly ISunlightForecast _sunlight;
    private readonly IEnergyHistoryApiClient _history;
    private readonly HistoryService _recorder;
    private readonly IHaContext _ha;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly WebSynchronisationConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AutoPlanService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private Dictionary<DateOnly, double?[]> _pastSolar = [];
    private Dictionary<DateOnly, double?[]> _pastUse = [];
    private Dictionary<DateTime, double> _todaySolar = [];
    private DateTimeOffset _historyReadAt = DateTimeOffset.MinValue;
    private DateTimeOffset _plannedAt = DateTimeOffset.MinValue;

    public AutoPlan? Latest { get; private set; }

    public AutoPlanService(ISunlightForecast sunlight, IEnergyHistoryApiClient history, HistoryService recorder, IHaContext ha,
        IDeviceSettingsPersistenceService settings, WebSynchronisationConfiguration configuration, TimeProvider timeProvider,
        ILogger<AutoPlanService> logger)
    {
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
            TimeZoneInfo zone = _timeProvider.LocalTimeZone;
            if (request.Now - _historyReadAt >= HistoryInterval)
            {
                await ReadHistoryAsync(request.Now, zone);
            }

            IReadOnlyDictionary<DateTime, double>? sunlightUtc = await _sunlight.GetAsync(CancellationToken.None);
            Dictionary<DateTime, double> sunlight = sunlightUtc?.ToDictionary(kv => TimeZoneInfo.ConvertTimeFromUtc(kv.Key, zone), kv => kv.Value) ?? [];

            List<AutoSlot> slots = BuildSlots(request, zone, sunlight, ReadPlannedDispatches());
            if (slots.Count == 0)
            {
                return null;
            }

            AutoBattery battery = new(request.CapacityKwh, request.CapacityKwh * request.FloorPercent / 100, request.ChargeKw,
                request.DischargeKw, request.ExportLimitW / 1000);
            AutoPlan plan = AutoPlanner.Plan(slots, battery, request.CapacityKwh * request.SocPercent / 100, request.CurrentAction, zone);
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

    private List<AutoSlot> BuildSlots(AutoPlanRequest request, TimeZoneInfo zone, Dictionary<DateTime, double> sunlight,
        List<(DateTimeOffset Start, DateTimeOffset End)> dispatches)
    {
        DateTime localNow = TimeZoneInfo.ConvertTime(request.Now, zone).DateTime;
        DateOnly today = DateOnly.FromDateTime(localNow);
        DateTimeOffset end = new(TimeZoneInfo.ConvertTimeToUtc(localNow.Date.AddDays(2), zone), TimeSpan.Zero);

        // Each hour from the start of today to the end, forecast once.
        List<DateTime> hours = [];
        for (DateTime h = localNow.Date; h < localNow.Date.AddDays(2); h = h.AddHours(1))
        {
            hours.Add(h);
        }

        Dictionary<DateTime, double> solar = SolarForecaster.Forecast(today, _pastSolar, sunlight, hours, _todaySolar);
        Dictionary<DateTime, double> load = LoadForecaster.Forecast(today, _pastUse, hours);
        List<PricePoint> prices = [.. request.Prices.OrderBy(p => p.At)];
        double cheapest = prices.Count > 0 ? prices.Min(p => p.ImportPence) : 0;

        List<AutoSlot> slots = [];
        DateTimeOffset start = request.Now;
        while (start < end)
        {
            DateTimeOffset boundary = new(start.Year, start.Month, start.Day, start.Hour, start.Minute >= 30 ? 30 : 0, 0, TimeSpan.Zero);
            DateTimeOffset next = boundary.AddMinutes(30);
            double slotHours = (next - start).TotalHours;
            DateTime localStart = TimeZoneInfo.ConvertTime(start, zone).DateTime;
            DateTime hourKey = new(localStart.Year, localStart.Month, localStart.Day, localStart.Hour, 0, 0);

            (double import, double export) = PriceAt(prices, start, zone);
            bool car = (slots.Count == 0 && request.CarChargingNow) || dispatches.Any(d => d.Start < next && d.End > start);
            if (car)
            {
                // Octopus bills the whole house at the cheap rate during a dispatch.
                import = Math.Min(import, cheapest);
            }

            bool vpp = request.Events.Any(e => e.Direction == VppEventDirection.Export && !e.OptedOut && e.Start < next && e.End > start);
            slots.Add(new AutoSlot(start, slotHours, import, export,
                solar.GetValueOrDefault(hourKey) * slotHours, load.GetValueOrDefault(hourKey, LoadForecaster.DefaultKwhPerHour) * slotHours,
                vpp, car, request.RuleAt(localStart)));
            start = next;
        }

        return slots;
    }

    /// <summary>The prices at an instant. Past the last known day, the same time a day earlier (Intelligent Octopus Go repeats daily).</summary>
    internal static (double Import, double Export) PriceAt(IReadOnlyList<PricePoint> ordered, DateTimeOffset at, TimeZoneInfo zone)
    {
        if (ordered.Count == 0)
        {
            return (0, 0);
        }

        DateOnly lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(ordered[^1].At, zone).DateTime);
        for (int back = 0; back < 3 && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime) > lastDay; back++)
        {
            at = at.AddDays(-1);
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
    private List<(DateTimeOffset, DateTimeOffset)> ReadPlannedDispatches()
    {
        List<(DateTimeOffset, DateTimeOffset)> windows = [];
        try
        {
            foreach (Entity entity in _ha.GetAllEntities())
            {
                if (!entity.EntityId.StartsWith("binary_sensor.octopus_energy_", StringComparison.Ordinal)
                    || !entity.EntityId.EndsWith("_intelligent_dispatching", StringComparison.Ordinal)
                    || entity.EntityState?.State is null or "unavailable")
                {
                    continue;
                }

                JsonElement? attributes = entity.EntityState?.AttributesJson;
                if (attributes is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("planned_dispatches", out JsonElement planned)
                    || planned.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement d in planned.EnumerateArray())
                {
                    if (d.TryGetProperty("start", out JsonElement s) && d.TryGetProperty("end", out JsonElement e)
                        && DateTimeOffset.TryParse(s.GetString(), out DateTimeOffset start) && DateTimeOffset.TryParse(e.GetString(), out DateTimeOffset end))
                    {
                        windows.Add((start, end));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read Octopus's planned dispatches");
        }

        return windows;
    }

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

            double?[] s = new double?[24];
            double?[] u = new double?[24];
            foreach (EnergyHistoryPointLike p in points.Where(p => p.Hour is >= 0 and < 24))
            {
                s[p.Hour] = p.Solar;
                DateTime hour = day.ToDateTime(new TimeOnly(p.Hour, 0));
                u[p.Hour] = car != null
                    ? Math.Max(0, p.House - car.GetValueOrDefault(hour))
                    : (p.House > CarHourKwh ? LoadForecaster.DefaultKwhPerHour : p.House);
                if (k == 0)
                {
                    todaySolar[hour] = p.Solar;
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
