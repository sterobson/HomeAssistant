using HomeAssistant.apps.Energy;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.CarChargers;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Services.Energy.Auto;
using HomeAssistant.Services.Energy.Octoplus;
using HomeAssistant.Services.Energy.Overrides;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Services.Notifications;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy;

internal class BatteryControlService : IInverterHealthSource, IPriceHealthSource
{
    private readonly IScheduler _scheduler;
    private readonly IElectricityMeter _electricityMeter;
    private readonly IHomeBattery _homeBattery;
    private readonly ICarCharger _carCharger;
    private readonly ILogger<BatteryControlService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IBatteryRulesPersistenceService _rulesPersistence;
    private readonly IElectricityRatesReader _ratesReader;
    private readonly IDeviceSettingsPersistenceService _deviceSettingsPersistence;
    private readonly IGracefulShutdownService _shutdownService;
    private readonly IVppEventSource _vppEvents;

    /// <summary>
    /// What the house is assumed to draw from the battery while waiting for, and during, a VPP event. A round, slightly
    /// high figure: holding a little too much back costs ~12p a kWh, running short costs ~£1.
    /// </summary>
    internal const double VppHouseLoadKw = 1.0;

    /// <summary>
    /// How fast the battery is assumed to charge when the planner works out how late it can leave charging. The
    /// battery has been seen taking 8.4 kW, but the car charger takes headroom from it, so this is cautious.
    /// </summary>
    internal const double VppMaxChargeKw = 5.0;

    /// <summary>Used when the export limit cannot be read: the value set on the inverter on 2026-12-01.</summary>
    internal const double VppDefaultExportLimitW = 3680;

    /// <summary>Used when device settings give no <c>minDischargePercent</c>: the inverter's own self-use floor on 2026-12-01.</summary>
    internal const double VppDefaultFloorPercent = 20;

    private readonly IAutoPlanService _autoPlans;

    /// <summary>Tunes the plan's forecasts from how wrong they have been (2026-12-02); null in tests that do not need it.</summary>
    private readonly IForecastTuning? _forecastTuning;
    private ForecastTuningDto? _publishedTuning;
    private string _publishedSessionsKey = string.Empty;
    private AutoPlan? _publishedAutoPlan;
    private AutoProjection? _publishedProjection;

    /// <summary>Set when rules, VPP events or usage boosts change, so the next pass re-makes the 7-day projection at once.</summary>
    private bool _forceProjection;

    /// <summary>
    /// Set when the import rate changes (and with <see cref="_forceProjection"/>), so the next pass re-makes the Auto plan
    /// and the projection at once instead of up to a minute and 15 minutes later: the prices they were made from are no
    /// longer the prices (2026-12-02: the rate went back to 35.6p at 11:00 while the page still showed the cheap plan).
    /// </summary>
    private bool _forceRePlan;

    /// <summary>Set when the owner's usage boosts change, so the next pass re-makes the Auto plan at once too (it is otherwise made at most once a minute).</summary>
    private bool _forceAutoPlan;

    /// <summary>The usage boosts the plans were last told about (<see cref="UsageBoosts.Key"/>), to notice a change.</summary>
    private string _usageBoostsKey = string.Empty;

    /// <summary>The forecast-tuning switches the plans were last told about (<see cref="TuningKey"/>), to notice a change.</summary>
    private string _tuningKey = string.Empty;

    // The owner's quick overrides (2026-12-02). The key of those the plans were last told about, to notice a settings change
    // that matters; the key of what was in force when a decision was last recorded (null: no pass yet), because a decision is
    // recorded when an override starts or ends even if the commanded state does not change; the id of the charge or
    // discharge that has reached its level; and the wake-up at the next start or end.
    private string _overridesKey = string.Empty;
    private string? _overrideDecisionKey;
    private string? _overrideReachedId;
    private IDisposable? _overrideWake;
    private DateTimeOffset? _overrideWakeAt;
    private DateTimeOffset? _overrideWakeDueAt;
    private static readonly TimeSpan MaxOverrideWake = TimeSpan.FromHours(12);
    private string? _overrideVppWarnedKey;

    private VppEvent? _lastPlanEvent;
    private VppBatteryFacts? _lastPlanFacts;
    private IReadOnlyList<PricePoint>? _lastPlanPrices;
    private readonly IBatteryDecisionApiClient _decisionApi;
    private readonly WebSynchronisationConfiguration _webConfiguration;
    private readonly List<BatteryDecisionDto> _pendingDecisions = [];
    private DateTimeOffset? _publishedPlanEventStart;
    private DateTimeOffset _publishedPlanAt = DateTimeOffset.MinValue;

    /// <summary>The zones as last resolved, so the plan's points can leave out the stretches inside Auto zones.</summary>
    private List<ResolvedZone>? _resolvedZones;
    private string _publishedAutoZonesKey = string.Empty;

    // The export limit, read live from the inverter; a fallback is logged once per outage, and an event's size once.
    private bool _exportLimitFallbackLogged;
    private (DateTimeOffset Start, double ExportLimitW, double CapacityKwh)? _loggedEventSize;
    private readonly List<IDisposable> _vppTriggers = [];
    private bool _vppHolding;

    /// <summary>The battery is charging because the latest time that reaches the event's level has come (<see cref="VppPlan.JustInTime"/>), so it carries on to that level.</summary>
    private bool _vppJustInTimeCharging;
    private VppPlanAction _previousVppAction = VppPlanAction.None;
    private DateTimeOffset? _vppCarWarnedFor;

    // Whether the inverter obeys (2026-12-02): it came back from a firmware update "Locked" and reverted every command.
    private readonly BatteryWriteGuard _writeGuard = new();
    private readonly ChargeWatch _chargeWatch = new();
    private bool _inverterLocked;
    private string? _inverterLockText;
    private const string InverterUnpublished = "(unpublished)";
    private string? _publishedInverterKey = InverterUnpublished;

    /// <summary>Set once the first pass after a start is done, so the plan that clears an old warning is not posted half-made.</summary>
    private bool _inverterPublishReady;
    private IDisposable? _writeGuardWake;
    private IDisposable? _carPauseWake;
    private readonly ICarChargerVppPause? _carPause;

    /// <summary>Switches the car charger on to take solar that would be wasted, and says when the car need not hold the battery (<see cref="CarChargerSolarSoak"/>, 2026-12-14).</summary>
    private readonly ICarSolarSoak? _carSoak;
    private IDisposable? _carSoakWake;

    // Octopus Power Downs (2026-12-08): the key of the joined session a decision was last recorded under (null: none), because a
    // decision is recorded when a session starts or ends even if the commanded state does not change; and the wake-up at the next.
    private readonly IPowerDownExport? _powerDown;
    private readonly IHappyHours? _happyHours;
    private string? _powerDownDecisionKey;
    private IDisposable? _powerDownWake;
    private DateTimeOffset? _powerDownWakeAt;

    // The Power Down top-up export (owner, 2026-12-15): a short force discharge early in each half hour of a joined session so the half hour's net
    // grid import ends under Octopus's baseline. The tracker integrates the grid's live readings and decides the bursts.
    private readonly IPowerDownBaselines? _baselines;
    private readonly PowerDownTopUpTracker _topUp = new();
    private IDisposable? _topUpWake;
    private DateTimeOffset _topUpBaselineHalf = DateTimeOffset.MinValue;
    private DateTimeOffset _topUpBaselineReadAt = DateTimeOffset.MinValue;
    private PowerDownBaseline _topUpBaseline = new(0, false);
    private string? _topUpBlockerLogged;

    // The trimmed export (2026-12-08): the watts the last pass held a forced export to by remote control (null: not trimming). While
    // it is set the inverter itself reads self-use, so that reading is taken as force discharging by the rules above it.
    private readonly IRemoteExport? _remoteExport;
    private int? _trimmedExportW;
    private IDisposable? _remoteExportWake;

    /// <summary>Steadies "the car is charging" so a few seconds of current cannot flip the inverter (<see cref="CarChargeDamper"/>, 2026-12-04).</summary>
    private readonly CarChargeDamper _carDamper;
    private IDisposable? _carDamperWake;

    /// <summary>Decides whether the charger's current can be believed at all: not when it has gone quiet, nor when the meter does not show it (<see cref="CarReadingGuard"/>, 2026-12-06).</summary>
    private readonly CarReadingGuard _carGuard = new();

    /// <summary>Whether, on the last pass, a plugged-in car's charger followed surplus, or Auto exports were held off for one that did not reach the grid (so the plans were told an export would not count).</summary>
    private bool _previousCarAbsorbsExport;

    /// <summary>Notices a forced export that goes into the house and not the grid, and holds Auto exports off (<see cref="ExportDiversionGuard"/>, 2026-12-14).</summary>
    private readonly ExportDiversionGuard _exportGuard = new();
    private IDisposable? _exportGuardWake;

    /// <summary>The "Never below" charge is under way (<see cref="NeverBelowGuard"/>): it carries on until the charge is back up to the zone's target.</summary>
    private bool _neverBelowCharging;

    /// <summary>A planned Auto charge is being held at "Aim no higher than" (<see cref="AimNoHigherGuard"/>).</summary>
    private bool _aimHolding;

    /// <summary>The battery is being stopped at its Never below level, so self-use does not take it under (<see cref="NeverBelowGuard.ShouldHoldAtLevel"/>).</summary>
    private bool _neverBelowHolding;

    private IDisposable? _feedInWake;

    /// <summary>Feed-in priority is not entered again before this: the house outgrew the sun while it was on (<see cref="FeedInGate"/>).</summary>
    private DateTimeOffset _feedInBlockedUntil = DateTimeOffset.MinValue;

    private BatteryZoneRules _currentRules = new();
    private List<EnergyRate> _cachedImportRates = [];
    private List<EnergyRate> _cachedExportRates = [];
    private List<PricingSlot> _cachedPricingSlots = [];

    /// <summary>
    /// Today's slots as Octopus published them, kept while a live override is laid over <see cref="_cachedPricingSlots"/> (null when
    /// none is). A plan repeats these, not the overridden ones, on the days past the last known one (a dispatch is a one-off).
    /// </summary>
    private List<PricingSlot>? _publishedTodaySlots;
    private List<PricingSlot> _cachedNextDayPricingSlots = [];

    /// <summary>The minute tomorrow's published rates stop at, as last logged (so the line is written once, not at every refresh).</summary>
    private int? _loggedUnpublishedFromMinute;
    private List<PricingSlot> _cachedPreviousDayPricingSlots = [];
    private DateTime _lastRatesRefresh = DateTime.MinValue;

    /// <summary>When the rates were last read (a test moves it to make them stale).</summary>
    internal DateTime LastRatesRefreshUtc { get => _lastRatesRefresh; set => _lastRatesRefresh = value; }
    private const int _ratesRefreshIntervalMinutes = 30;
    private const int _noPricesRetryMinutes = 5;
    internal const int HysteresisPercent = 2;

    private bool _initialized;
    private readonly SemaphoreSlim _initSemaphore = new(1, 1);
    private readonly SemaphoreSlim _setBatteryStateSemaphore = new(1, 1);

    private double? _previousUnitPriceRate = null;
    private double? _previousHomeBatteryChargePct = null;
    private bool _previousIsCarCharging = false;
    private string? _previousActiveZoneRuleId = null;
    private bool _previousIsBatteryAtTarget = false;
    private BatteryState _previousBatteryState = BatteryState.Unknown;
    private double? _graduatedInitialPercent = null;
    private ActiveRateOverride? _activeOverride = null;

    internal record ActiveRateOverride(int StartMinutes, int EndMinutes, double SensorImportRate, DateTime Date);

    public BatteryControlService(IScheduler scheduler, IElectricityMeter electricityMeter,
                                 IHomeBattery homeBattery, ICarCharger carCharger,
                                 ILogger<BatteryControlService> logger, TimeProvider timeProvider,
                                 IBatteryRulesPersistenceService rulesPersistence,
                                 IElectricityRatesReader ratesReader,
                                 IDeviceSettingsPersistenceService deviceSettingsPersistence,
                                 IGracefulShutdownService shutdownService,
                                 IVppEventSource vppEvents,
                                 IBatteryDecisionApiClient decisionApi,
                                 WebSynchronisationConfiguration webConfiguration,
                                 IAutoPlanService autoPlans,
                                 IForecastTuning? forecastTuning = null,
                                 ICarChargerVppPause? carPause = null,
                                 IPowerDownExport? powerDown = null,
                                 IHappyHours? happyHours = null,
                                 IRemoteExport? remoteExport = null,
                                 ICarSolarSoak? carSoak = null,
                                 IPowerDownBaselines? baselines = null)
    {
        _baselines = baselines;
        _carSoak = carSoak;
        _remoteExport = remoteExport;
        _powerDown = powerDown;
        _happyHours = happyHours;
        _carPause = carPause;
        _autoPlans = autoPlans;
        _forecastTuning = forecastTuning;
        _vppEvents = vppEvents;
        _decisionApi = decisionApi;
        _webConfiguration = webConfiguration;
        _scheduler = scheduler;
        _electricityMeter = electricityMeter;
        _homeBattery = homeBattery;
        _carCharger = carCharger;
        _logger = logger;
        _timeProvider = timeProvider;
        _carDamper = new CarChargeDamper(timeProvider);
        _tuningKey = TuningKey(null);
        _rulesPersistence = rulesPersistence;
        _ratesReader = ratesReader;
        _deviceSettingsPersistence = deviceSettingsPersistence;
        _shutdownService = shutdownService;
    }

    public void Start()
    {
        // Start the persistence service and load rules
        _scheduler.Schedule(TimeSpan.FromSeconds(new Random().Next(10, 60)), async () =>
        {
            try
            {
                await EnsureInitializedAsync();
                await SetBatteryState("app startup");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during battery control startup");
            }
        });

        // Listen for rule changes from the UI via SignalR
        _rulesPersistence.RulesUpdated += async () =>
        {
            try
            {
                _currentRules = await _rulesPersistence.GetRulesAsync();
                _forceProjection = true;
                // The outside-zones setting may have changed what Auto keeps or whether the gaps are Auto at all
                _forceAutoPlan = true;
                _logger.LogInformation("Battery zone rules updated via SignalR, now have {Count} rules, outside zones: {Behaviour} (at least {Min}%)",
                    _currentRules.Rules.Count, _currentRules.DefaultBehaviour, _currentRules.DefaultAutoMinPercent);
                await SetBatteryState("rules updated");
            }
            catch (ObjectDisposedException)
            {
                _logger.LogDebug("Ignoring RulesUpdated callback - app context has been disposed");
            }
        };

        // The owner added, changed or cancelled a usage boost (2026-12-02): they ride in the device settings, so this is the
        // "device-settings-changed" event. Re-plan at once, the Auto plan and the projection both, rather than at the next
        // check; any other settings change is left alone.
        _deviceSettingsPersistence.SettingsUpdated += async () =>
        {
            try
            {
                DateTimeOffset changedAt = _timeProvider.GetUtcNow();
                BatterySettingsDto? battery = (await _deviceSettingsPersistence.GetSettingsAsync())?.Battery;
                string key = UsageBoosts.Key(UsageBoosts.Current(battery?.UsageBoosts, changedAt));
                string overrides = BatteryOverrides.Key(BatteryOverrides.Current(battery?.UsageBoosts, changedAt));
                string tuningKey = TuningKey(battery);
                if (key == _usageBoostsKey && overrides == _overridesKey && tuningKey == _tuningKey)
                {
                    return;
                }

                // Which of the three changed, for the log and the reason (overrides first, then tuning, then boosts).
                bool overridesChanged = overrides != _overridesKey;
                bool tuningChanged = tuningKey != _tuningKey;
                string what = overridesChanged ? "Battery overrides" : tuningChanged ? "Forecast tuning" : "Usage boosts";
                string reason = overridesChanged ? "battery overrides changed" : tuningChanged ? "forecast tuning changed" : "usage boosts changed";
                _usageBoostsKey = key;
                _overridesKey = overrides;
                _tuningKey = tuningKey;
                _forceProjection = true;
                _forceAutoPlan = true;
                _logger.LogInformation("{What} changed via device settings, re-planning", what);
                await SetBatteryState(reason);
            }
            catch (ObjectDisposedException)
            {
                _logger.LogDebug("Ignoring SettingsUpdated callback - app context has been disposed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling a usage boost change");
            }
        };

        // Run every 10 minutes, in case there's been a state change we somehow missed.
        _scheduler.SchedulePeriodic(TimeSpan.FromMinutes(10), async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await RefreshRatesIfStaleAsync();
                await SetBatteryState("periodic check");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in periodic battery state check");
            }
        });

        // Car battery has changed current
        _carCharger.OnChargerCurrentChanged(async _ =>
        {
            try
            {
                await SetBatteryState("car charger current changed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling car charger current change");
            }
        });

        // Octopus added, moved or withdrew a planned smart charge (2026-12-04: it re-plans at about :28 and :58 every half hour). The Auto plan,
        // and the projection that carries the dispatch dips the battery page draws, were made from the old windows: re-make both at once and
        // run a pass, so the page's dips appear and disappear within seconds instead of at the next 15-minute projection.
        _carCharger.PlannedDispatchesChanged += async () =>
        {
            try
            {
                _forceProjection = true;
                _forceAutoPlan = true;
                _logger.LogInformation("Octopus's planned dispatches changed, re-planning");
                await SetBatteryState("Octopus dispatches changed");
            }
            catch (ObjectDisposedException)
            {
                _logger.LogDebug("Ignoring PlannedDispatchesChanged callback - app context has been disposed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling a change to Octopus's planned dispatches");
            }
        };

        // A Power Down appeared or was joined: the plans were made without it, so re-make both.
        if (_powerDown != null)
        {
            _powerDown.Changed += async () =>
            {
                try
                {
                    _forceProjection = true;
                    _forceAutoPlan = true;
                    await SetBatteryState("Power Down sessions changed");
                }
                catch (ObjectDisposedException)
                {
                    _logger.LogDebug("Ignoring Power Down callback - app context has been disposed");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error handling a change to the Power Down sessions");
                }
            };
        }

        // A Happy Hour was booked or dropped: re-make both plans, which buy differently around a free hour.
        if (_happyHours != null)
        {
            _happyHours.Changed += async () =>
            {
                try
                {
                    _forceProjection = true;
                    _forceAutoPlan = true;
                    await SetBatteryState("Booked Happy Hours or joined Power Ups changed");
                }
                catch (ObjectDisposedException)
                {
                    _logger.LogDebug("Ignoring Happy Hour callback - app context has been disposed");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error handling a change to the booked Happy Hours");
                }
            };
        }

        // Home battery capacity has changed
        _homeBattery.OnBatteryChargePercentChanged(async _ =>
        {
            try
            {
                await SetBatteryState("battery percent changed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling battery percent change");
            }
        });

        // The battery use mode has changed, possibly by the battery's own management logic,
        // or entering TOU mode according to a schedule.
        _homeBattery.OnBatteryUseModeChanged(async () =>
        {
            try
            {
                await SetBatteryState("battery use mode changed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling battery use mode change");
            }
        });

        // The inverter's lock changed: warn, and tell the battery page.
        _homeBattery.OnLockStateChanged(async () =>
        {
            try
            {
                await SetBatteryState("inverter lock state changed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling inverter lock state change");
            }
        });

        // A VPP event announced, changed or cancelled: re-plan now, and act at its exact start and end rather than at
        // the next 10-minute check (an event is often only an hour long).
        _vppEvents.EventsChanged += async () =>
        {
            try
            {
                _forceProjection = true;
                ScheduleVppTriggers();
                await SetBatteryState("VPP events changed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling a VPP event change");
            }
        };
        ScheduleVppTriggers();

        // Listen for the import unit rate changing
        _electricityMeter.OnCurrentRatePerKwhChanged(async change => await OnImportRateChangedAsync(change.New));
    }

    /// <summary>
    /// The import rate changed: lay it over the published rates, then decide again with the Auto plan and the projection
    /// re-made at once (the plan was made from prices that are no longer the prices) and published straight away.
    /// </summary>
    internal async Task OnImportRateChangedAsync(double? newImportRate)
    {
        try
        {
            await ReactToRateChangeAsync(newImportRate);
            _forceRePlan = true;
            _forceProjection = true;
            await SetBatteryState("import rate changed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling import rate change");
        }
    }

    private async Task EnsureInitializedAsync()
    {
        if (_initialized)
            return;

        await _initSemaphore.WaitAsync();
        try
        {
            if (_initialized)
                return;

            _logger.LogInformation("Battery control service initializing: loading rules and refreshing rates");
            await _deviceSettingsPersistence.StartAsync();
            await _rulesPersistence.StartAsync();
            _currentRules = await _rulesPersistence.GetRulesAsync();
            _logger.LogInformation("Loaded {Count} battery zone rules on startup", _currentRules.Rules.Count);
            await RefreshRatesAsync();
            _initialized = true;
        }
        finally
        {
            _initSemaphore.Release();
        }
    }

    private List<PricingSlot> GetExtendedPricingSlots()
    {
        List<PricingSlot> withPrevious = PricingSlot.ExtendWithPreviousDay(_cachedPricingSlots, _cachedPreviousDayPricingSlots);
        return PricingSlot.ExtendWithNextDay(withPrevious, _cachedNextDayPricingSlots);
    }

    internal async Task RefreshRatesAsync()
    {
        try
        {
            DateTime now = _timeProvider.GetLocalNow().DateTime;
            DateTime dayStart = now.Date;
            DateTime dayEnd = dayStart.AddDays(1);
            DateTime nextDayEnd = dayStart.AddDays(2);

            _cachedImportRates = await _ratesReader.GetElectricityImportRatesAsync(dayStart.ToUniversalTime(), dayEnd.ToUniversalTime());
            _cachedExportRates = await _ratesReader.GetElectricityExportRatesAsync(dayStart.ToUniversalTime(), dayEnd.ToUniversalTime());
            _cachedPricingSlots = PricingSlot.FromEnergyRatesExact(_cachedImportRates, _cachedExportRates, now);
            _publishedTodaySlots = null;
            _lastRatesRefresh = DateTime.UtcNow;

            // Fetch yesterday's rates for cross-midnight zone detection (start of cheap period before midnight)
            try
            {
                DateTime previousDayStart = dayStart.AddDays(-1);
                List<EnergyRate> previousDayImport = await _ratesReader.GetElectricityImportRatesAsync(previousDayStart.ToUniversalTime(), dayStart.ToUniversalTime());
                List<EnergyRate> previousDayExport = await _ratesReader.GetElectricityExportRatesAsync(previousDayStart.ToUniversalTime(), dayStart.ToUniversalTime());
                _cachedPreviousDayPricingSlots = PricingSlot.FromEnergyRatesExact(previousDayImport, previousDayExport, now.Date.AddDays(-1));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch previous-day rates for cross-midnight detection, continuing without");
                _cachedPreviousDayPricingSlots = [];
            }

            // Octopus publishes some tariffs only a day or so ahead (Flux: to 02:00 tomorrow), so today can stop short too, just after midnight.
            _cachedPricingSlots = CompleteToday(_cachedPricingSlots, now);

            // Fetch tomorrow's rates for cross-midnight zone detection
            try
            {
                List<EnergyRate> nextDayImport = await _ratesReader.GetElectricityImportRatesAsync(dayEnd.ToUniversalTime(), nextDayEnd.ToUniversalTime());
                List<EnergyRate> nextDayExport = await _ratesReader.GetElectricityExportRatesAsync(dayEnd.ToUniversalTime(), nextDayEnd.ToUniversalTime());
                List<PricingSlot> nextDay = PricingSlot.FromEnergyRatesExact(nextDayImport, nextDayExport, now.Date.AddDays(1));

                // Where Octopus has published only the start of tomorrow, the rest of it follows today's daily pattern rather than the last rate
                // held flat: held flat, the planner saw no cheap window and no peak on any day ahead (Kevin on Flux, 3 December 2026).
                (int? importFrom, int? exportFrom) = PricingSlot.UncoveredFrom(nextDayImport, nextDayExport, now.Date.AddDays(1));
                if (importFrom != null || exportFrom != null)
                {
                    int firstUnpublished = Math.Min(importFrom ?? int.MaxValue, exportFrom ?? int.MaxValue);
                    if (firstUnpublished != _loggedUnpublishedFromMinute)
                    {
                        _loggedUnpublishedFromMinute = firstUnpublished;
                        _logger.LogInformation(
                            "Octopus has published tomorrow's rates only to {Time:00}:{Minute:00}; the rest repeats today's daily pattern until the rest is out",
                            firstUnpublished / 60, firstUnpublished % 60);
                    }
                }
                else
                {
                    _loggedUnpublishedFromMinute = null;
                }

                _cachedNextDayPricingSlots = PricingSlot.CompleteFromPreviousDay(nextDay, _cachedPricingSlots, (importFrom, exportFrom));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch next-day rates for cross-midnight detection, continuing with today only");
                _cachedNextDayPricingSlots = [];
            }

            ReapplyActiveOverride(now);

            _logger.LogInformation("Refreshed rates: {ImportCount} import, {ExportCount} export rates, {SlotCount} pricing slots for {Date:yyyy-MM-dd}",
                _cachedImportRates.Count, _cachedExportRates.Count, _cachedPricingSlots.Count, dayStart);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh rate data");
        }
    }

    /// <summary>Today's slots with any part of the day Octopus has not published yet taken from yesterday's pattern (<see cref="PricingSlot.CompleteFromPreviousDay"/>).</summary>
    private List<PricingSlot> CompleteToday(List<PricingSlot> slots, DateTime now) =>
        PricingSlot.CompleteFromPreviousDay(slots, _cachedPreviousDayPricingSlots, PricingSlot.UncoveredFrom(_cachedImportRates, _cachedExportRates, now));

    private void ReapplyActiveOverride(DateTime now)
    {
        if (_activeOverride == null)
            return;

        int currentMinutes = now.Hour * 60 + now.Minute;

        // Clear expired overrides or overrides from a previous day
        if (now.Date != _activeOverride.Date || currentMinutes >= _activeOverride.EndMinutes)
        {
            _activeOverride = null;
            return;
        }

        _publishedTodaySlots = PricingSlot.CopyOf(_cachedPricingSlots);
        _cachedPricingSlots = ApplyRateOverride(
            _cachedPricingSlots,
            _activeOverride.StartMinutes,
            _activeOverride.EndMinutes,
            _activeOverride.SensorImportRate);

        _logger.LogInformation(
            "Re-applied active rate override after refresh: {Rate}p/kWh, minutes {Start}-{End}",
            _activeOverride.SensorImportRate, _activeOverride.StartMinutes, _activeOverride.EndMinutes);
    }

    internal async Task RefreshRatesIfStaleAsync()
    {
        // With no prices for today (Octopus's rates not known yet, or only one side's: a missing rate is left out, never priced 0) it
        // asks again after 5 minutes, as the rates reader does, not after 30.
        int interval = _cachedPricingSlots.Count == 0 ? _noPricesRetryMinutes : _ratesRefreshIntervalMinutes;
        if (_lastRatesRefresh.AddMinutes(interval) < DateTime.UtcNow)
        {
            await RefreshRatesAsync();
        }
    }

    internal ResolvedZone? GetActiveZone(int currentMinutes)
    {
        List<ResolvedZone> zones = BatteryZoneResolver.ResolveAllZones(_currentRules, GetExtendedPricingSlots());
        return ZoneAt(zones, DefaultZone(_currentRules), currentMinutes);
    }

    /// <summary>
    /// Whether Auto plans the battery at a local time, a drawn Auto zone or, where no zone covers it, the default
    /// (owner, 2026-12-02). <b>The one place that question is answered</b>: anything that asks "is this time Auto?" (the
    /// VPP reserve published for an event, say) goes through here rather than looking at the rules for Auto zones.
    /// </summary>
    internal bool IsAutoAt(DateTime local)
    {
        List<ResolvedZone> zones = BatteryZoneResolver.ResolveAllZones(_currentRules, GetExtendedPricingSlots());
        return IsAutoAt(zones, DefaultZone(_currentRules), local.Hour * 60 + local.Minute);
    }

    internal static bool IsAutoAt(List<ResolvedZone> zones, ResolvedZone? defaultZone, int minuteOfDay) =>
        ZoneAt(zones, defaultZone, minuteOfDay)?.Action == BatteryZoneAction.Auto;

    /// <summary>
    /// The zone in force at a minute of the day: the best drawn zone, or else the default's stand-in (null when the
    /// default is self-use). A drawn zone of any kind beats the default, a drawn Auto zone keeping its own minimum.
    /// </summary>
    internal static ResolvedZone? ZoneAt(List<ResolvedZone> zones, ResolvedZone? defaultZone, int minuteOfDay) =>
        FindBestZone(zones, minuteOfDay) ?? defaultZone;

    /// <summary>
    /// The stand-in zone for times no zone covers when the owner chose Auto for them (null for self-use). Its target is the
    /// least charge Auto keeps, as a drawn Auto zone's is.
    /// </summary>
    internal static ResolvedZone? DefaultZone(BatteryZoneRules rules) =>
        rules.DefaultBehaviour == BatteryDefaultBehaviour.Auto
            ? new ResolvedZone
            {
                RuleId = string.Empty,
                StartMinutes = 0,
                EndMinutes = 1440,
                Action = BatteryZoneAction.Auto,
                TargetPercent = rules.DefaultAutoMinPercent,
                NeverBelowPercent = rules.DefaultAutoNeverBelowPercent,
                MaxPercent = rules.DefaultAutoMaxPercent,
                IsDefault = true
            }
            : null;

    /// <summary>True when some minute of the day is covered by no drawn zone, so the default applies somewhere.</summary>
    internal static bool HasUncoveredTime(List<ResolvedZone> zones)
    {
        for (int minute = 0; minute < 1440; minute++)
        {
            if (!zones.Any(z => BatteryZoneResolver.IsMinuteInZone(minute, z.StartMinutes, z.EndMinutes)))
            {
                return true;
            }
        }

        return false;
    }

    internal static ResolvedZone? FindBestZone(List<ResolvedZone> zones, int currentMinutes)
    {
        ResolvedZone? best = null;
        foreach (ResolvedZone zone in zones)
        {
            if (!BatteryZoneResolver.IsMinuteInZone(currentMinutes, zone.StartMinutes, zone.EndMinutes))
                continue;

            if (best == null)
            {
                best = zone;
                continue;
            }

            // Priority 0: any manual zone overrides an Auto zone, so a zone drawn by hand always wins.
            if ((zone.Action == BatteryZoneAction.Auto) != (best.Action == BatteryZoneAction.Auto))
            {
                if (best.Action == BatteryZoneAction.Auto) best = zone;
                continue;
            }

            // Priority 1: Smart zones override fixed zones
            if (zone.IsSmart != best.IsSmart)
            {
                if (zone.IsSmart) best = zone;
                continue;
            }

            // Priority 2: Import overrides export (same smartness)
            if (zone.Action != best.Action)
            {
                if (zone.Action == BatteryZoneAction.Import) best = zone;
                continue;
            }

            // Priority 3: Higher target percent wins (same smartness + action)
            if (zone.TargetPercent > best.TargetPercent)
            {
                best = zone;
            }
        }
        return best;
    }

    public async Task SetBatteryState(string trigger)
    {
        try
        {
            await EnsureInitializedAsync();
            await _setBatteryStateSemaphore.WaitAsync();

            double? currentUnitPriceRate = _electricityMeter.CurrentRatePerKwh;
            double? homeBatteryChargePct = _homeBattery.CurrentChargePercent;
            // The car counts as charging once its current has been above 1 A for 10 s, until it has been under for 30 s (2026-12-04): a Super
            // Eco charger started the car for a few seconds at a time and the inverter followed every one. No reading ahead of time wakes
            // a steady current, so a pass is scheduled for the moment the answer would change.
            // First the charger's reading must be believable (2026-12-06): Home Assistant kept an offline Hypervolt's 27.7 A for 3 h 44 min.
            CarReading carReading = _carGuard.Observe(_timeProvider.GetUtcNow(), _carCharger.ChargerCurrent, _carCharger.LastReportedAt,
                FeedInGate.HouseLoadW(_homeBattery.LivePower), FormatLocalTime);
            LogCarReading(carReading);
            bool isCarCharging = carReading.Believed ? _carDamper.Observe(carReading.Amps) : _carDamper.Distrust();
            ScheduleCarDamperWake(Soonest(_carDamper.ChangesIn, carReading.CheckAgainIn));

            // A car the app itself switched on to soak wasted solar (2026-12-14) is in Eco or Super Eco, so it takes only what would be exported:
            // never the battery's energy, so the battery is not held for it and keeps its plan. Without this the car's current would stop the
            // battery, mark the plan's first slot as a car slot and re-plan, which changes the waste the soak was switched on for. The charge
            // mode is read live: if it is no longer a surplus mode (Octopus's Boost for a dispatch, or a person) the car is held for as ever.
            bool carChargingRaw = isCarCharging;
            bool carSoaking = isCarCharging && _carSoak != null && _carSoak.SuppressesCarHold(_carCharger.ChargeMode);
            if (carSoaking)
            {
                _logger.LogDebug("The car is soaking wasted solar in {Mode}: the battery is not held for it", _carCharger.ChargeMode);
                isCarCharging = false;
            }

            // Whether a forced export would go into the car (plugged in, charger following surplus), read live on every pass, never kept.
            // With the charger quiet this is what Home Assistant still holds, not "no car" (2026-12-14).
            bool carAbsorbsExport = ReadCarAbsorbsExport(out bool carFromQuietCharger);

            DateTime now = _timeProvider.GetLocalNow().DateTime;
            int currentMinutes = now.Hour * 60 + now.Minute;
            // What the inverter's mode reads, and what it is doing: under a trimmed export it reads self-use while the remote control
            // exports, so the rules (and their hysteresis) see the export, and only the write guard sees the mode.
            BatteryState inverterMode = _homeBattery.GetHomeBatteryState();
            BatteryState currentHomeBatteryState = _trimmedExportW != null && inverterMode == BatteryState.NormalTOU
                ? BatteryState.ForceDischarging
                : inverterMode;
            ReportInverterLock();

            // An export that does not reach the grid (2026-12-14): whatever is taking it (a charger following surplus that the guard above
            // did not see, a load that started, ...), Auto exports are held off for a while. Only Auto's are stopped, below; the others are
            // logged and recorded. What was being sent is the trimmed power, else the inverter's export limit; nothing unknown is judged.
            DateTimeOffset exportGuardAt = _timeProvider.GetUtcNow();
            ExportDiversionVerdict diversion = _exportGuard.Observe(exportGuardAt, currentHomeBatteryState == BatteryState.ForceDischarging,
                _trimmedExportW is { } trimmedW ? trimmedW : _homeBattery.MaximumExportRateW > 0 ? _homeBattery.MaximumExportRateW : null, _homeBattery.LivePower);
            if (diversion.Tripped)
            {
                _logger.LogWarning(
                    "The battery's export is not reaching the grid: {Export} W reached it of the {Sent} W sent, while the house load rose from {Baseline} W to {Load} W. Something is taking it (a car charger following surplus?). Auto exports are held off until {Until:HH:mm}",
                    diversion.ExportW?.ToString("F0"), diversion.SentW?.ToString("F0"), diversion.BaselineW?.ToString("F0"), diversion.LoadW?.ToString("F0"),
                    TimeZoneInfo.ConvertTime(diversion.BlockedUntil ?? exportGuardAt, _timeProvider.LocalTimeZone));
            }

            bool exportPaused = diversion.Blocked;
            ScheduleExportGuardWake(diversion.CheckAgainIn);

            // What the plans are told: no forced export while the car would take it, nor while an export is being held off after one that did not reach the grid.
            bool exportsBlocked = carAbsorbsExport || exportPaused;

            // Set the battery's max charging current, which is 50A minus whatever the car is drawing
            double hypervoltCurrent = carReading.Amps ?? 0;
            _homeBattery.SetMaxChargeCurrentHeadroom((int)hypervoltCurrent);

            // Resolve zones from current rules + pricing slots and find the active zone
            List<ResolvedZone> resolvedZones = BatteryZoneResolver.ResolveAllZones(_currentRules, GetExtendedPricingSlots());
            ResolvedZone? defaultZone = DefaultZone(_currentRules);
            ResolvedZone? activeZone = ZoneAt(resolvedZones, defaultZone, currentMinutes);
            _resolvedZones = resolvedZones;
            string? activeZoneRuleId = activeZone?.RuleId;

            // Graduated target: interpolate from initial battery % toward target over zone duration
            double effectiveTargetPercent = activeZone?.TargetPercent ?? 0;
            if (activeZone != null && activeZone.GraduatedTarget && activeZone.Action != BatteryZoneAction.Auto && homeBatteryChargePct.HasValue)
            {
                // Only capture the initial percent when first entering this zone
                if (activeZoneRuleId != _previousActiveZoneRuleId || !_graduatedInitialPercent.HasValue)
                {
                    ResolvedZone? precedingZone = resolvedZones.Find(z => z != activeZone && z.EndMinutes == activeZone.StartMinutes);
                    _graduatedInitialPercent = precedingZone != null
                        ? precedingZone.TargetPercent
                        : activeZone.Action == BatteryZoneAction.Export ? 100 : 0;
                }

                int elapsed = BatteryZoneResolver.GetElapsedMinutes(currentMinutes, activeZone.StartMinutes, activeZone.EndMinutes);
                int totalDuration = activeZone.EndMinutes - activeZone.StartMinutes;
                double progress = Math.Clamp((double)elapsed / totalDuration, 0.0, 1.0);
                effectiveTargetPercent = _graduatedInitialPercent.Value + (activeZone.TargetPercent - _graduatedInitialPercent.Value) * progress;
            }

            await NoteUsageBoostsAsync();

            // An Axle VPP event: while one is coming the zones may not export what it needs, and the plan may charge or
            // hold the battery for it; while an export event runs, it discharges whatever the zones say.
            VppPlan vppPlan = await BuildVppPlanAsync(homeBatteryChargePct);
            bool isAuto = activeZone?.Action == BatteryZoneAction.Auto;
            if (isAuto && vppPlan.Action != VppPlanAction.Discharge)
            {
                // The Auto plan prices VPP events itself; only the discharge during an event is laid over it.
                vppPlan = VppPlan.Nothing("Auto zone: the plan prepares for VPP events itself");
            }

            double zoneOwnTargetPercent = effectiveTargetPercent;
            if (vppPlan.Action is VppPlanAction.Reserve or VppPlanAction.Hold or VppPlanAction.Charge
                && activeZone?.Action == BatteryZoneAction.Export)
            {
                effectiveTargetPercent = Math.Max(effectiveTargetPercent, vppPlan.ReservePercent);
            }
            else if (vppPlan.Action == VppPlanAction.Charge && activeZone?.Action == BatteryZoneAction.Import)
            {
                effectiveTargetPercent = Math.Max(effectiveTargetPercent, vppPlan.TargetPercent);
            }

            bool isBatteryAtTarget = true;
            if (activeZone != null && homeBatteryChargePct.HasValue)
            {
                if (activeZone.Action == BatteryZoneAction.Import)
                {
                    isBatteryAtTarget = homeBatteryChargePct.Value >= effectiveTargetPercent;
                }
                else
                {
                    isBatteryAtTarget = homeBatteryChargePct.Value <= effectiveTargetPercent;
                }
            }

            BatteryState desiredHomeBatteryState;

            // We're inside an active zone - use zone-driven logic with hysteresis
            if (activeZone?.Action == BatteryZoneAction.Import)
            {
                // Zone says charge (import)
                if (homeBatteryChargePct >= effectiveTargetPercent)
                {
                    // At or above target - stop charging
                    desiredHomeBatteryState = isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;
                }
                else if (currentHomeBatteryState == BatteryState.ForceCharging)
                {
                    // Already charging and below target - keep charging
                    desiredHomeBatteryState = BatteryState.ForceCharging;
                }
                else if (homeBatteryChargePct <= effectiveTargetPercent - HysteresisPercent)
                {
                    // 2%+ below target and not charging - start charging
                    desiredHomeBatteryState = BatteryState.ForceCharging;
                }
                else
                {
                    // Within hysteresis band and not charging - don't start
                    desiredHomeBatteryState = isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;
                }
            }
            else if (activeZone?.Action == BatteryZoneAction.Export)
            {
                // Zone says discharge (export)
                if (homeBatteryChargePct <= effectiveTargetPercent)
                {
                    // At or below target - stop discharging
                    desiredHomeBatteryState = isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;
                }
                else if (currentHomeBatteryState == BatteryState.ForceDischarging)
                {
                    // Already discharging and above target - keep discharging
                    desiredHomeBatteryState = BatteryState.ForceDischarging;
                }
                else if (homeBatteryChargePct >= effectiveTargetPercent + HysteresisPercent)
                {
                    // 2%+ above target and not discharging - start discharging
                    desiredHomeBatteryState = BatteryState.ForceDischarging;
                }
                else
                {
                    // Within hysteresis band and not discharging - don't start
                    desiredHomeBatteryState = isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;
                }
            }
            else if (isCarCharging)
            {
                // No active zone, car is charging - pause the battery
                desiredHomeBatteryState = BatteryState.Stopped;
            }
            else
            {
                // No active zone, no car charging - normal TOU
                desiredHomeBatteryState = BatteryState.NormalTOU;
            }

            // An Auto zone: the plan for now decides.
            PlannedSlot? autoSlot = null;
            string? feedInGateReason = null;
            if (isAuto && homeBatteryChargePct.HasValue)
            {
                autoSlot = await GetAutoSlotAsync(activeZone!, resolvedZones, defaultZone, homeBatteryChargePct.Value, currentHomeBatteryState,
                    isCarCharging, exportsBlocked,
                    force: _forceRePlan || _forceAutoPlan || isCarCharging != _previousIsCarCharging || exportsBlocked != _previousCarAbsorbsExport);
                if (autoSlot != null && exportsBlocked && autoSlot.Action is AutoAction.Export or AutoAction.FeedIn)
                {
                    // The same rule the plan follows, as a guard for a plan made before the car was plugged in or put in Super Eco (it may be a
                    // minute old): a forced export would be read as surplus by the charger and go into the car, which starts it, which stops
                    // the export, round and round (2026-12-04). A VPP export event is laid over this below and stands: the car is paused instead.
                    _logger.LogDebug("Not exporting: {Why} ({Reason})", exportPaused ? "the last export did not reach the grid" : "the car is plugged in and its charger follows surplus", autoSlot.Reason);
                    autoSlot = autoSlot with
                    {
                        Action = AutoAction.SelfUse,
                        Reason = exportPaused ? DescribeExportPaused(diversion) : DescribeCarAbsorbs(carFromQuietCharger),
                    };
                }

                if (autoSlot != null)
                {
                    desiredHomeBatteryState = ToBatteryState(autoSlot.Action, isCarCharging);
                    desiredHomeBatteryState = ApplyFeedInGate(desiredHomeBatteryState, currentHomeBatteryState, homeBatteryChargePct,
                        isCarCharging, out feedInGateReason);
                }

                // "Aim no higher than" (2026-12-14): the plan a charge follows may be a minute old, and the inverter keeps charging until it
                // is told otherwise, so a charge stops at the level the plan gave this slot as soon as the battery is there. The plan made from
                // the real charge would not charge past it either; this is for the minute between. Before Never below, the VPP plan and the
                // owner's boosts, which are not held to it.
                if (autoSlot is { Action: AutoAction.Charge, AimCapKwh: { } aimCapKwh } && _homeBattery.BatteryCapacitykWh > 0)
                {
                    double capPercent = aimCapKwh / _homeBattery.BatteryCapacitykWh * 100;
                    bool holdAtCap = AimNoHigherGuard.ShouldHold(homeBatteryChargePct.Value, capPercent, _aimHolding);
                    _aimHolding = holdAtCap;
                    if (holdAtCap)
                    {
                        autoSlot = autoSlot with
                        {
                            Action = AutoAction.Hold,
                            Reason = AimNoHigherGuard.Reason(capPercent, activeZone!.MaxPercent),
                        };
                        desiredHomeBatteryState = ToBatteryState(AutoAction.Hold, isCarCharging);
                    }
                }
                else
                {
                    _aimHolding = false;
                }

                // At Never below the plan has the battery stop and the house use the grid, but it calls that self-use, and an inverter whose own
                // minimum is lower carries on discharging in self-use: it went to 14%, and the guard below bought it back up to 20% at the
                // day rate (2026-12-17). So it is stopped there. Not while the sun covers the house: that is how it charges again.
                _neverBelowHolding = autoSlot is { Action: AutoAction.SelfUse }
                    && autoSlot.SolarKwh < autoSlot.LoadKwh
                    && NeverBelowGuard.ShouldHoldAtLevel(homeBatteryChargePct.Value, activeZone!.NeverBelowPercent, _neverBelowHolding);
                if (_neverBelowHolding)
                {
                    autoSlot = autoSlot! with
                    {
                        Action = AutoAction.Hold,
                        Reason = $"Holding at {homeBatteryChargePct.Value:F0}%: the battery is down to its Never below {activeZone!.NeverBelowPercent}%, so the house uses the grid",
                    };
                    desiredHomeBatteryState = ToBatteryState(AutoAction.Hold, isCarCharging);
                }
            }

            // "Never below" (owner, 2026-12-04): an Auto zone imports to charge the battery whenever its charge falls under the zone's level,
            // back up to the zone's target, whatever the plan or the car says. Under the VPP plan and the owner's boosts, which can still
            // override it, and kept until the charge is back so it does not stop and start at the level.
            string? neverBelowReason = null;
            if (isAuto && homeBatteryChargePct.HasValue)
            {
                bool charge = NeverBelowGuard.ShouldCharge(homeBatteryChargePct.Value, activeZone!.TargetPercent, activeZone.NeverBelowPercent,
                    _neverBelowCharging);
                if (charge)
                {
                    double recoverTo = NeverBelowGuard.RecoverToPercent(activeZone.TargetPercent, activeZone.NeverBelowPercent);
                    neverBelowReason = _neverBelowCharging
                        ? $"Charging back to {recoverTo:F0}%: the battery fell below its Never below {activeZone.NeverBelowPercent}%"
                        : $"Charging to {recoverTo:F0}%: the battery is below its Never below {activeZone.NeverBelowPercent}%";
                    desiredHomeBatteryState = BatteryState.ForceCharging;
                    if (!_neverBelowCharging)
                    {
                        _logger.LogWarning("The battery is on {Charge}%, below its Never below {NeverBelow}%: charging it from the grid to {Target}%",
                            homeBatteryChargePct.Value.ToString("F0"), activeZone.NeverBelowPercent, recoverTo.ToString("F0"));
                    }
                }
                else if (_neverBelowCharging)
                {
                    _logger.LogInformation("The battery is back on {Charge}%: the Never below charge is done", homeBatteryChargePct.Value.ToString("F0"));
                }

                _neverBelowCharging = charge;
            }
            else if (!isAuto)
            {
                _neverBelowCharging = false;
                _neverBelowHolding = false;
            }

            // In a joined Power Down nothing is bought that need not be: a charge from a rule or an older plan waits, unless the battery
            // is down at its floor. A VPP export event always comes first (owner, 2026-12-08): in one the session counts for nothing, and
            // with one ahead no charge is stopped, since it may be what the event needs. Never below and the owner's boosts still win.
            DateTimeOffset powerDownAt = _timeProvider.GetUtcNow();
            PowerDownSession? powerDownNow = _powerDown?.Running(powerDownAt);
            bool vppAhead = false;
            if (powerDownNow != null)
            {
                IReadOnlyList<VppEvent> soon = _vppEvents.EventsBetween(powerDownAt, powerDownAt + TimeSpan.FromHours(24)) ?? [];
                vppAhead = PowerDownRules.VppExportBetween(soon, powerDownAt, powerDownAt + TimeSpan.FromHours(24));
                if (PowerDownRules.VppExportBetween(soon, powerDownAt, powerDownAt.AddTicks(1)))
                {
                    powerDownNow = null;
                }
            }

            bool powerDownStoppedCharge = false;
            if (powerDownNow != null && !vppAhead && neverBelowReason == null
                && desiredHomeBatteryState is BatteryState.ForceCharging or BatteryState.FeedInPriority)
            {
                double powerDownFloor = isAuto && activeZone!.NeverBelowPercent > 0 ? activeZone.NeverBelowPercent : VppDefaultFloorPercent;
                if (homeBatteryChargePct > powerDownFloor)
                {
                    desiredHomeBatteryState = isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;
                    powerDownStoppedCharge = true;
                }
            }

            string powerDownKey = powerDownNow?.Id ?? string.Empty;
            bool powerDownChanged = powerDownKey != (_powerDownDecisionKey ?? string.Empty);
            SchedulePowerDownWake();

            BatteryState zoneDesiredState = desiredHomeBatteryState;
            desiredHomeBatteryState = ApplyVppPlan(vppPlan, desiredHomeBatteryState, currentHomeBatteryState, homeBatteryChargePct, isCarCharging);

            // The owner's quick overrides (2026-12-02) go last, over zones, Auto and the VPP plan alike, and before the inverter
            // guard below, so a command an override sends is judged and held back like any other.
            DateTimeOffset overrideNow = _timeProvider.GetUtcNow();
            (List<BatteryOverride> overrides, double overrideFloorPercent) = await ReadOverridesAsync(overrideNow);
            BatteryOverrideEffect overrideEffect = BatteryOverrides.At(overrides, overrideNow);
            OverrideApplication applied = BatteryOverrideRules.Apply(overrideEffect, desiredHomeBatteryState, currentHomeBatteryState,
                homeBatteryChargePct, isCarCharging, overrideFloorPercent, ref _overrideReachedId,
                vppExportEvent: vppPlan.Action == VppPlanAction.Discharge, autoPlanDecided: autoSlot != null);
            string overrideKey = overrideEffect.Key;
            bool overrideChanged = overrideKey != (_overrideDecisionKey ?? BatteryOverrideEffect.None.Key);
            string? overrideReason = DescribeOverride(overrideEffect, applied, overrideChanged, vppPlan, overrideNow);
            desiredHomeBatteryState = applied.State;
            ScheduleOverrideWake(overrides, overrideNow);

            // An export that went into the house but is not Auto's to stop (a VPP export event, the owner's discharge boost, a manual export
            // zone): it carries on, and the record and the log say what was seen. Auto exports are held off either way.
            string? exportDiversionNote = null;
            if (diversion.Tripped && desiredHomeBatteryState == BatteryState.ForceDischarging)
            {
                string keptBy = vppPlan.Action == VppPlanAction.Discharge ? "a VPP export event"
                    : overrideEffect.Mode is { Kind: BatteryOverrideKind.Discharge } ? "a battery boost to discharge"
                    : overrideEffect.Level is { DischargeDown: true } ? "a battery action to discharge"
                    : "a battery rule to export";
                exportDiversionNote = $"only {diversion.ExportW / 1000.0:0.##} kW of the {diversion.SentW / 1000.0:0.##} kW export reached the grid and the house load is {diversion.LoadW / 1000.0:0.##} kW, so something follows surplus; the export carries on because of {keptBy}";
                _logger.LogWarning("The export carries on although it is not reaching the grid, because of {KeptBy}; Auto exports are held off", keptBy);
            }

            // The car's charging is paused for an export event, and put back after it (owner, 2026-12-03). On every pass, whatever else this
            // pass does, so a pause is always lifted; it awaits only the decision, never the switch command.
            // The car charger switched on for wasted solar (2026-12-14) is decided first, so the VPP pause is never handed a charger the soak owns:
            // it would pause it and later put it back on with nobody to switch it off. The soak itself stops ahead of an event.
            SolarSoakOutcome soak = await UpdateCarSoakAsync(desiredHomeBatteryState);
            string? carPauseNote = soak.HoldsCharger
                ? null
                : await UpdateCarPauseAsync(vppPlan, homeBatteryChargePct, carChargingRaw, overrideEffect);

            // The Power Down top-up (owner, 2026-12-15) goes over the owner's battery actions like nothing else does: it only runs where none
            // is in force. It is decided after the car pause, which it needs confirmed.
            TopUpOutcome topUp = await UpdatePowerDownTopUpAsync(desiredHomeBatteryState, vppPlan, homeBatteryChargePct, overrideFloorPercent,
                activeZone, isCarCharging || carChargingRaw, carAbsorbsExport, carFromQuietCharger, exportPaused, !overrideEffect.IsNone);
            if (topUp.Step.Export)
            {
                // The zones' own decision, as far as the decision record's "cause" goes: the top-up is not the VPP plan's doing.
                if (zoneDesiredState == desiredHomeBatteryState)
                {
                    zoneDesiredState = BatteryState.ForceDischarging;
                }

                desiredHomeBatteryState = BatteryState.ForceDischarging;
            }
            string? carReadingNote = soak.Note == null ? carReading.Note : carReading.Note == null ? soak.Note : $"{carReading.Note}; {soak.Note}";
            // The car charger being switched on or off, or left off, for wasted solar is a thing the owner will ask about, so it gets its row on the
            // strip even when the battery's own state does not change (the battery is not held while the car soaks, so often it will not).
            bool soakStepRecorded = soak.Note != null
                && soak.Step.Kind is SolarSoakKind.SwitchOn or SolarSoakKind.SwitchOff or SolarSoakKind.LeaveOff;

            // Did the inverter keep the last command? Asked on every pass, even when nothing needs sending: a command is
            // judged only 30 s after it was sent, and nothing is sent again for the same state before then.
            DateTimeOffset passAt = _timeProvider.GetUtcNow();
            _chargeWatch.Observe(passAt, desiredHomeBatteryState == BatteryState.ForceCharging, homeBatteryChargePct);

            // A forced export at a time that has had a Power Down is held under the limit by remote control, over self-use; every
            // other export is the inverter's own force discharge. This also stops the remote control once it is not wanted, before
            // any new mode is sent.
            int? previousTrimW = _trimmedExportW;
            _trimmedExportW = await UpdateRemoteExportAsync(desiredHomeBatteryState, inverterMode, vppPlan, homeBatteryChargePct,
                overrideFloorPercent, passAt);
            bool trimChanged = _trimmedExportW != previousTrimW;
            BatteryState command = _trimmedExportW != null ? BatteryState.NormalTOU : desiredHomeBatteryState;

            WriteAssessment assessment = _writeGuard.Assess(command, inverterMode, passAt);
            ReportWriteAssessment(assessment, command, inverterMode);
            if (assessment.WakeAt.HasValue)
            {
                ScheduleWriteGuardWake(assessment.WakeAt.Value, passAt);
            }

            PowerDownNote? powerDownNote = powerDownNow == null ? null : new PowerDownNote(powerDownNow, powerDownStoppedCharge,
                topUp.Step.Export && desiredHomeBatteryState == BatteryState.ForceDischarging ? topUp.Step.Reason : null);

            if (command != inverterMode && assessment.Verdict != WriteVerdict.Send)
            {
                // Held back, so no write, no decision record and no "Battery state changed" line: each of those would
                // otherwise repeat for every revert, which is how 2,938 of them piled up overnight.
                _logger.LogDebug("Not sending {DesiredHomeBatteryState} to the inverter ({Verdict}); triggered by {TriggeredBy}",
                    command, assessment.Verdict, trigger);
            }
            else if (command != inverterMode)
            {
                _homeBattery.SetHomeBatteryState(command);
                _writeGuard.NoteSent(command, passAt);
                ScheduleWriteGuardWake(passAt + BatteryWriteGuard.ReadBackAfter, passAt);
                RecordDecision(desiredHomeBatteryState, zoneDesiredState, vppPlan, activeZone, zoneOwnTargetPercent,
                    effectiveTargetPercent, homeBatteryChargePct, isCarCharging, autoSlot, overrideReason, feedInGateReason, carPauseNote, neverBelowReason, carReadingNote,
                    powerDownNote, _trimmedExportW, exportDiversionNote);
                _overrideDecisionKey = overrideKey;
                _powerDownDecisionKey = powerDownKey;

                _logger.LogInformation(
                    "Battery state changed:\n" +
                    " * Home battery on {HomeBatteryChargePct}% (was {PreviousHomeBatteryChargePct}%)\n" +
                    " * Active zone: {ActiveZone}\n" +
                    " * Battery state changed from {CurrentHomeBatteryState} to {DesiredHomeBatteryState}\n" +
                    " * Current unit price £{CurrentUnitPriceRate} (was £{PreviousUnitPriceRate})\n" +
                    " * Hypervolt current {HypervoltCurrent}A\n" +
                    " * Zone rules: {ZoneRuleCount}, resolved zones: {ResolvedZoneCount}\n" +
                    " * VPP: {VppPlan}\n" +
                    " * Triggered by {TriggeredBy}",
                    homeBatteryChargePct?.ToString("F0"),
                    _previousHomeBatteryChargePct?.ToString("F0"),
                    activeZone is { IsDefault: true }
                        ? $"Auto by default, aiming for {activeZone.TargetPercent}% and never below {activeZone.NeverBelowPercent}% (no zone covers this time)"
                    : activeZone != null
                        ? $"{activeZone.Action} to {effectiveTargetPercent:F0}% ({activeZone.StartMinutes / 60:00}:{activeZone.StartMinutes % 60:00}-{activeZone.EndMinutes % 1440 / 60:00}:{activeZone.EndMinutes % 1440 % 60:00})"
                        : "none",
                    StateName(inverterMode),
                    StateName(command),
                    currentUnitPriceRate?.ToString("F3"),
                    _previousUnitPriceRate?.ToString("F3"),
                    hypervoltCurrent.ToString("F0"),
                    _currentRules.Rules.Count,
                    resolvedZones.Count,
                    vppPlan.Reason,
                    trigger
                );
            }

            else if (overrideChanged || powerDownChanged || trimChanged || exportDiversionNote != null || soakStepRecorded)
            {
                // An override started, changed or ended without the commanded state changing (a "don't export" over self-use,
                // a hold while the car had already stopped the battery, a cancel that leaves things as they were), or a trimmed
                // export started or ended over self-use, or an export that goes into the house carries on: the strip still needs
                // its row, so record it. No mode is sent.
                RecordDecision(desiredHomeBatteryState, zoneDesiredState, vppPlan, activeZone, zoneOwnTargetPercent,
                    effectiveTargetPercent, homeBatteryChargePct, isCarCharging, autoSlot, overrideReason, feedInGateReason, carPauseNote, neverBelowReason, carReadingNote,
                    powerDownNote, _trimmedExportW, exportDiversionNote);
                _overrideDecisionKey = overrideKey;
                _powerDownDecisionKey = powerDownKey;
            }

            // The 7-day projection goes last, once the battery has been told what to do: it must never delay that.
            await UpdateProjectionAsync(resolvedZones, defaultZone, activeZone, homeBatteryChargePct, desiredHomeBatteryState, isCarCharging, exportsBlocked,
                force: _forceProjection || isCarCharging != _previousIsCarCharging || exportsBlocked != _previousCarAbsorbsExport);
            _forceProjection = false;
            _forceRePlan = false;
            _forceAutoPlan = false;

            if (!_inverterPublishReady)
            {
                _inverterPublishReady = true;
                PublishPlanIfDue(_lastPlanEvent, _lastPlanFacts, _lastPlanPrices);
            }

            _previousHomeBatteryChargePct = homeBatteryChargePct;
            _previousIsCarCharging = isCarCharging;
            _previousCarAbsorbsExport = exportsBlocked;
            _previousUnitPriceRate = currentUnitPriceRate;
            _previousBatteryState = desiredHomeBatteryState;
            _previousActiveZoneRuleId = activeZoneRuleId;
            _previousIsBatteryAtTarget = isBatteryAtTarget;
        }
        finally
        {
            _setBatteryStateSemaphore.Release();
        }
    }

    /// <summary>
    /// The owner's quick overrides that have not ended, and the level a discharge goes down to when it names none. Reading
    /// them must never stop a pass: unreadable settings mean none. Remembers which it saw, so a later settings change is compared
    /// with what was really in use.
    /// </summary>
    private async Task<(List<BatteryOverride> Overrides, double FloorPercent)> ReadOverridesAsync(DateTimeOffset now)
    {
        try
        {
            BatterySettingsDto? battery = (await _deviceSettingsPersistence.GetSettingsAsync())?.Battery;
            List<BatteryOverride> overrides = BatteryOverrides.Current(battery?.UsageBoosts, now);
            _overridesKey = BatteryOverrides.Key(overrides);
            return (overrides, battery?.MinDischargePercent ?? VppDefaultFloorPercent);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the battery overrides; treating them as none");
            return ([], VppDefaultFloorPercent);
        }
    }

    /// <summary>
    /// What to say in the decision record when an override is why the battery does what it does ("Charging now: your override
    /// until 12:00"), or null when it is not (or has nothing new to say). Over a VPP export event it says so, and warns once
    /// per event: the owner's call wins, and the event earns less or nothing.
    /// </summary>
    private string? DescribeOverride(BatteryOverrideEffect effect, OverrideApplication applied, bool changed, VppPlan vppPlan, DateTimeOffset now)
    {
        BatteryOverride? shown = effect.Level ?? effect.Mode ?? effect.NoExport;

        // A level entry says something only when it decides (it is acting, or has just started, changed or ended): where it leaves things
        // as the zones and Auto had them, their own reason stands.
        if (shown == null || !(effect.Mode != null || applied.Changed || changed))
        {
            return null;
        }

        TimeZoneInfo zone = _timeProvider.LocalTimeZone;
        string reason = shown.Kind == BatteryOverrideKind.Level && shown.Moves
            ? BatteryOverrides.LevelReason(shown, applied.Activity, BatteryOverrides.Until(shown.End, zone, now))
            : BatteryOverrides.Reason(shown, zone, now, live: true);
        if (vppPlan.Action == VppPlanAction.Discharge && vppPlan.Event != null && applied.State != BatteryState.ForceDischarging)
        {
            string at = TimeZoneInfo.ConvertTime(vppPlan.Event.Start, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
            reason += $" (instead of the VPP export event at {at})";
            string warnKey = $"{shown.Id}|{vppPlan.Event.Start:O}";
            if (_overrideVppWarnedKey != warnKey)
            {
                _overrideVppWarnedKey = warnKey;
                _logger.LogWarning("A battery override is in force during a VPP export event: the override wins, so the event earns less or nothing ({Reason})", reason);
            }
        }

        if (effect.Mode is { Kind: BatteryOverrideKind.Charge or BatteryOverrideKind.Discharge } mode && applied.State is BatteryState.NormalTOU or BatteryState.Stopped
            && _overrideReachedId == mode.Id)
        {
            reason += mode.Kind == BatteryOverrideKind.Charge ? " (reached its level)" : " (reached its floor)";
        }

        return reason;
    }

    /// <summary>
    /// Asks for another pass the moment an override starts or ends, so neither waits for the 10-minute check, and with the Auto
    /// plan and the projection re-made at once, since what they were made from has just changed.
    /// </summary>
    private void ScheduleOverrideWake(IReadOnlyList<BatteryOverride> overrides, DateTimeOffset now)
    {
        DateTimeOffset? next = BatteryOverrides.NextBoundaryAfter(overrides, now);

        // An entry may be planned up to a year ahead (2026-12-15), and a timer that long is not safe on every platform's clock, so a far boundary
        // is waited for in stretches: the wake that falls short of it only asks for a pass, which schedules the next stretch.
        DateTimeOffset? wakeAt = next.HasValue && next.Value - now > MaxOverrideWake ? now + MaxOverrideWake : next;
        if (next == _overrideWakeAt && (!_overrideWakeDueAt.HasValue || _overrideWakeDueAt.Value > now))
        {
            return;
        }

        _overrideWake?.Dispose();
        _overrideWake = null;
        _overrideWakeAt = next;
        _overrideWakeDueAt = wakeAt;
        if (!wakeAt.HasValue)
        {
            return;
        }

        bool reachesBoundary = wakeAt == next;
        _overrideWake = _scheduler.Schedule(wakeAt.Value - now + TimeSpan.FromSeconds(1), async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                if (reachesBoundary)
                {
                    _forceProjection = true;
                    _forceAutoPlan = true;
                }

                await SetBatteryState(reachesBoundary ? "a battery override started or ended" : "a long wait for a battery override");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error at a battery override boundary");
            }
        });
    }

    /// <summary>A real reading of the lock select, not a blank or HA's "unavailable" / "unknown".</summary>
    internal static bool IsLockReading(string? lockState) =>
        !string.IsNullOrWhiteSpace(lockState)
        && !string.Equals(lockState.Trim(), "unavailable", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(lockState.Trim(), "unknown", StringComparison.OrdinalIgnoreCase);

    internal static bool IsLocked(string? lockState) => string.Equals(lockState?.Trim(), "Locked", StringComparison.OrdinalIgnoreCase);

    /// <summary>Warns once when the inverter's lock reads "Locked" (also when it already is at startup), and says when it clears.</summary>
    private void ReportInverterLock()
    {
        string? lockText = _homeBattery.LockState;
        if (!IsLockReading(lockText))
        {
            // "unavailable", "unknown" or nothing (solax entities blipped to unknown around the firmware update) is no
            // information: keep the last reading rather than warn "no longer locked" and then "locked" again.
            return;
        }

        bool locked = IsLocked(lockText);
        _inverterLockText = string.IsNullOrWhiteSpace(lockText) ? null : lockText;
        if (locked == _inverterLocked)
        {
            return;
        }

        _inverterLocked = locked;
        if (locked)
        {
            _logger.LogWarning(
                "The inverter is locked (lock state: Locked), so it is likely to ignore the battery's commands: it accepts mode writes and reverts them about 13 s later");
        }
        else
        {
            _logger.LogInformation("The inverter is no longer locked (lock state: {LockState})", lockText);

            // The owner's test is "unlock it and see a write survive": do not make that wait out a long back-off.
            _writeGuard.EndBackOff();
        }

        PublishPlanIfDue(_lastPlanEvent, _lastPlanFacts, _lastPlanPrices);
    }

    /// <summary>Logs what <see cref="BatteryWriteGuard"/> found, once per outage for the warning, and publishes the change.</summary>
    private void ReportWriteAssessment(WriteAssessment assessment, BatteryState wanted, BatteryState read)
    {
        if (assessment.WarnNow)
        {
            _logger.LogWarning(
                "The inverter reverted the battery mode: wanted {Wanted}, reads {Read}.{LockNote} Not sending it again for {BackOff}, doubling to at most {MaxBackOff}",
                wanted, read, _inverterLocked ? " Its lock state is Locked." : string.Empty,
                _writeGuard.CurrentBackOff, BatteryWriteGuard.MaxBackOff);
        }
        else if (assessment.RevertedNow)
        {
            _logger.LogInformation("The inverter reverted {Wanted} again (reads {Read}); not sending it again for {BackOff}",
                wanted, read, _writeGuard.CurrentBackOff);
        }
        else if (assessment.HeldNow)
        {
            _logger.LogInformation("The inverter kept {Wanted}: it is obeying the battery's commands again", wanted);
        }

        if (assessment.RevertedNow || assessment.HeldNow)
        {
            PublishPlanIfDue(_lastPlanEvent, _lastPlanFacts, _lastPlanPrices);
        }
    }

    /// <summary>
    /// Pauses or resumes the car charger for a VPP export event or a joined Power Down (<see cref="ICarChargerVppPause"/>) and returns what the decision record should
    /// say about it. Never throws and never waits for the switch: the pause must not be able to delay or break the battery's own command, and
    /// a failure here leaves the car charging, which is the safe way to fail.
    /// </summary>
    private async Task<string?> UpdateCarPauseAsync(VppPlan plan, double? soc, bool isCarCharging, BatteryOverrideEffect effect)
    {
        if (_carPause == null)
        {
            return null;
        }

        try
        {
            bool batteryHasEnergy = soc.HasValue && plan.Action == VppPlanAction.Discharge && soc.Value >= plan.TargetPercent + HysteresisPercent;
            bool boostStopsExport = effect.StopsVppExport;
            // A joined Power Down running now: the car's charging is paused for it (owner, 2026-12-15) when the car is plugged in. A VPP
            // export event, if one is running, comes first inside the pause.
            DateTimeOffset at = _timeProvider.GetUtcNow();
            PowerDownSession? session = _powerDown?.Running(at);
            CarPauseWindow? powerDownWindow = session == null ? null : new CarPauseWindow(CarPauseSource.PowerDown, session.Start, session.End);
            bool plugged = (_carCharger.IsPluggedIn ?? _carCharger.LastKnownIsPluggedIn) == true;
            CarPauseOutcome outcome = await _carPause.EvaluateAsync(plan, batteryHasEnergy, isCarCharging, boostStopsExport, powerDownWindow, plugged);
            if (outcome.CheckAgainIn is { } again)
            {
                ScheduleCarPauseCheck(again);
            }

            return outcome.Note;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error pausing or resuming the car charger for a VPP export event or Power Down");
            return null;
        }
    }

    /// <summary>
    /// Switches the car charger on to take wasted solar, or off again (<see cref="ICarSolarSoak"/>, owner, 2026-12-14). Never throws and never waits
    /// for the switch, for the same reasons as <see cref="UpdateCarPauseAsync"/>: a failure here leaves the charger as it is.
    /// </summary>
    private async Task<SolarSoakOutcome> UpdateCarSoakAsync(BatteryState desired)
    {
        if (_carSoak == null)
        {
            return SolarSoakOutcome.Idle;
        }

        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();

            // A forced export (a zone's or boost's, or a trimmed one) would be taken by a car in a surplus mode, which is what the export guard
            // exists to stop (gotcha 68); the soak never starts under one and ends if one begins.
            bool batteryExporting = desired == BatteryState.ForceDischarging || _trimmedExportW != null;

            // An export event running, about to start, or just ended: the VPP pause owns the charger around it.
            IReadOnlyList<VppEvent> near = _vppEvents.EventsBetween(now - CarSolarSoak.VppLead, now + CarSolarSoak.VppLead) ?? [];
            bool vppNear = PowerDownRules.VppExportBetween(near, now - CarSolarSoak.VppLead, now + CarSolarSoak.VppLead);

            // The same for a joined Power Down (2026-12-15): the car's charging is paused for the session, so the soak must neither start in it
            // nor hold a charger the pause is about to take.
            vppNear = vppNear || (_powerDown != null && (_powerDown.Running(now) != null || _powerDown.Running(now + CarSolarSoak.VppLead) != null
                || _powerDown.Running(now - CarSolarSoak.VppLead) != null));

            SolarSoakOutcome outcome = await _carSoak.EvaluateAsync(_autoPlans.LatestProjection, batteryExporting, vppNear);
            if (outcome.CheckAgainIn is { } again)
            {
                ScheduleCarSoakCheck(again);
            }

            return outcome;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error switching the car charger for wasted solar");
            return SolarSoakOutcome.Idle;
        }
    }

    /// <summary>Another pass once a soak command has had time to land, or when its hold or window ends, so the charger is judged from what it reads.</summary>
    private void ScheduleCarSoakCheck(TimeSpan after)
    {
        _carSoakWake?.Dispose();
        _carSoakWake = _scheduler.Schedule(after + TimeSpan.FromSeconds(1), async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await SetBatteryState("checking the car charger for wasted solar");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking the car charger for wasted solar");
            }
        });
    }

    /// <summary>
    /// True when the car is plugged in and its charger follows surplus (Hypervolt Eco or Super Eco), so a forced export would go into the
    /// car. Read live from the charger on every call; unreadable or absent means false, and the battery then behaves as it always did.
    /// </summary>
    private bool ReadCarAbsorbsExport() => ReadCarAbsorbsExport(out _);

    /// <summary>
    /// <b>While the charger has gone quiet this uses what Home Assistant still holds</b> (<see cref="ICarCharger.LastKnownIsPluggedIn"/> and
    /// <see cref="ICarCharger.LastKnownChargeMode"/>), not null: on 2026-12-14 "stale = unknown = no car" let the plan force-export into a
    /// plugged-in Super Eco car whose charger had stopped reporting 30 minutes earlier, and 7 kWh went into the car. A plug state and a mode
    /// change rarely, so the last ones are the best answer; the cost of being wrong (the car was unplugged since) is the exports of a day
    /// held back as self-use, which the log and the decision record say. The charging current's claim is handled apart, by <see cref="CarReadingGuard"/>.
    /// </summary>
    /// <param name="fromQuietCharger">True when the answer depends on a value the charger has not confirmed lately (it reads null live).</param>
    private bool ReadCarAbsorbsExport(out bool fromQuietCharger)
    {
        fromQuietCharger = false;
        try
        {
            // The app itself has paused the charger for a window that is still running and the switch reads off: nothing is taking anything, so a
            // forced export cannot go into the car (2026-12-15; a VPP event's pause and a Power Down's alike). Only the app's own pause counts.
            if (_carPause?.IsPauseConfirmed(_timeProvider.GetUtcNow()) == true)
            {
                return false;
            }

            bool? livePlugged = _carCharger.IsPluggedIn;
            string? liveMode = _carCharger.ChargeMode;
            bool? plugged = livePlugged ?? _carCharger.LastKnownIsPluggedIn;
            string? mode = string.IsNullOrWhiteSpace(liveMode) ? _carCharger.LastKnownChargeMode : liveMode;
            bool absorbs = CarSurplusMode.AbsorbsExport(plugged, mode);
            fromQuietCharger = absorbs && (livePlugged == null || string.IsNullOrWhiteSpace(liveMode));
            return absorbs;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read whether the car is plugged in and in a surplus mode");
            return false;
        }
    }

    /// <summary>The plan's reason while Auto exports are held off after one that went into the house, with what was read and when the hold-off ends.</summary>
    private string DescribeExportPaused(ExportDiversionVerdict verdict)
    {
        string until = verdict.BlockedUntil is { } end ? FormatLocalTime(end) : "later";
        string at = verdict.TrippedAt is { } when ? FormatLocalTime(when) : "earlier";
        return $"Self-use: the export went into the house ({verdict.LoadW / 1000.0:0.##} kW load), not the grid ({verdict.ExportW / 1000.0:0.##} kW of the {verdict.SentW / 1000.0:0.##} kW sent reached it at {at}); something follows surplus. Exports are held off until {until}";
    }

    /// <summary>The plan's reason when the car would take an export; with a quiet charger it says whose word that is.</summary>
    private string DescribeCarAbsorbs(bool fromQuietCharger)
    {
        string reason = "Self-use: the car is plugged in and its charger follows surplus, so an export would go into the car, not the grid";
        if (!fromQuietCharger)
        {
            return reason;
        }

        DateTimeOffset? since = _carCharger.LastReportedAt;
        return $"{reason} (the car charger has not reported{(since.HasValue ? $" since {FormatLocalTime(since.Value)}" : string.Empty)}, so its last known plug state and mode are used)";
    }

    /// <summary>Another pass while a forced export is in force (a car that starts charging from it sends nothing to wake the controller), and when a hold-off ends.</summary>
    private void ScheduleExportGuardWake(TimeSpan? after)
    {
        _exportGuardWake?.Dispose();
        _exportGuardWake = null;
        if (after == null)
        {
            return;
        }

        _exportGuardWake = _scheduler.Schedule(after.Value, async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await SetBatteryState("checking the export reaches the grid");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking that the export reaches the grid");
            }
        });
    }

    private string FormatLocalTime(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, _timeProvider.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static TimeSpan? Soonest(TimeSpan? first, TimeSpan? second) =>
        first == null ? second : second == null ? first : first < second ? first : second;

    /// <summary>Says once, in the log, when the charger goes quiet or comes back, and when the meter stops or starts agreeing with its claim.</summary>
    private void LogCarReading(CarReading reading)
    {
        if (reading.Event == CarReadingEvent.None)
        {
            return;
        }

        if (reading.Event.HasFlag(CarReadingEvent.WentStale))
        {
            _logger.LogWarning("The car charger has not reported since {Since}: its reading ({Amps} A) is {Treated}",
                reading.LastReportedAt.HasValue ? FormatLocalTime(reading.LastReportedAt.Value) : "unknown", (reading.ClaimedWatts / CarReadingGuard.Volts).ToString("F1"),
                reading.Believed ? "kept only while the meter does not contradict it" : "ignored");
        }

        if (reading.Event.HasFlag(CarReadingEvent.ReportingAgain))
        {
            _logger.LogInformation("The car charger is reporting again");
        }

        if (reading.Event.HasFlag(CarReadingEvent.ContradictedByMeter))
        {
            _logger.LogWarning("The car charger reports {Claimed} W but the grid shows {Load} W: ignoring the charger's reading",
                reading.ClaimedWatts.ToString("F0"), reading.LoadWatts?.ToString("F0") ?? "unknown");
        }

        if (reading.Event.HasFlag(CarReadingEvent.MeterAgreesAgain))
        {
            _logger.LogInformation("The meter shows the car's draw again: the charger's reading counts");
        }
    }

    /// <summary>Another pass at the moment the damped "car is charging" is due to change, since a steady current sends no further change to wake the controller.</summary>
    private void ScheduleCarDamperWake(TimeSpan? changesIn)
    {
        _carDamperWake?.Dispose();
        _carDamperWake = null;
        if (changesIn == null)
        {
            return;
        }

        _carDamperWake = _scheduler.Schedule(changesIn.Value + TimeSpan.FromSeconds(1), async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await SetBatteryState("car charging settled");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking whether the car is charging");
            }
        });
    }

    /// <summary>Another pass once a switch command has had time to land (or the switch could not be read), so the charger is judged from what it reads.</summary>
    private void ScheduleCarPauseCheck(TimeSpan after)
    {
        _carPauseWake?.Dispose();
        _carPauseWake = _scheduler.Schedule(after + TimeSpan.FromSeconds(1), async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await SetBatteryState("checking the car charger");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking the car charger");
            }
        });
    }

    /// <summary>
    /// Asks for another pass at the moment the guard next has something to say (30 s after a command, or when a
    /// back-off ends), since an inverter that obeys or one that is ignored changes nothing HA would report.
    /// </summary>
    private void ScheduleWriteGuardWake(DateTimeOffset at, DateTimeOffset now)
    {
        _writeGuardWake?.Dispose();
        TimeSpan delay = at - now + TimeSpan.FromSeconds(1);
        _writeGuardWake = _scheduler.Schedule(delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay, async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await SetBatteryState("checking the inverter obeyed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking whether the inverter obeyed");
            }
        });
    }

    /// <summary>The prices the controller is planning with, for the "electricity prices are missing" notification.</summary>
    public PriceFacts GetPriceFacts() => new(
        [.. _cachedPricingSlots.Select(s => new PriceSlot(s.TimeMinutes, s.ImportPrice, s.ExportPrice))],
        [.. _cachedNextDayPricingSlots.Select(s => new PriceSlot(s.TimeMinutes, s.ImportPrice, s.ExportPrice))]);

    /// <summary>What the inverter is doing with the battery's commands, for the "inverter ignoring the battery" notification.</summary>
    public InverterFacts GetInverterFacts()
    {
        (DateTimeOffset? since, double? atStart, double? now) = _chargeWatch.Snapshot;
        bool ignoring = _writeGuard.InOutage;
        return new InverterFacts(ignoring, _inverterLocked, ignoring ? _writeGuard.OutageWanted?.ToString() : null,
            ignoring ? _writeGuard.OutageRead?.ToString() : null, since, atStart, now);
    }

    /// <summary>The inverter's problem for the battery page, or null while it is unlocked and obeying.</summary>
    private InverterStatusDto? BuildInverterStatus()
    {
        bool ignoring = _writeGuard.InOutage;
        if (!_inverterLocked && !ignoring)
        {
            return null;
        }

        return new InverterStatusDto
        {
            LockState = _inverterLockText,
            Locked = _inverterLocked,
            IgnoringCommands = ignoring,
            Wanted = ignoring ? _writeGuard.OutageWanted?.ToString() : null,
            Reads = ignoring ? _writeGuard.OutageRead?.ToString() : null,
            Since = ignoring ? _writeGuard.OutageSince?.UtcDateTime.ToString("O") : null
        };
    }

    private static string? InverterKey(InverterStatusDto? status) =>
        status == null ? null : $"{status.Locked}|{status.IgnoringCommands}|{status.LockState}|{status.Wanted}|{status.Reads}|{status.Since}";

    /// <summary>
    /// Remembers which usage boosts this pass plans with, so a later settings change is compared with what was really in use.
    /// Without it the first change after a start is compared with "none": cancelling the only boost, which was there when the
    /// app started, would look like no change and no re-plan would be forced.
    /// </summary>
    private async Task NoteUsageBoostsAsync()
    {
        try
        {
            DeviceSettingsDto? settings = await _deviceSettingsPersistence.GetSettingsAsync();
            _usageBoostsKey = UsageBoosts.Key(UsageBoosts.Current(settings?.Battery?.UsageBoosts, _timeProvider.GetUtcNow()));
            _tuningKey = TuningKey(settings?.Battery);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the usage boosts to remember them");
        }
    }

    /// <summary>The forecast-tuning switches (2026-12-02), as text: a change of either re-plans at once, like a change of the usage boosts or the overrides.</summary>
    private static string TuningKey(BatterySettingsDto? battery) =>
        $"tuning:{battery?.ForecastTuning ?? true}|solar:{battery?.ForecastTuningSolar ?? false}";

    private async Task<VppPlan> BuildVppPlanAsync(double? stateOfChargePercent)
    {
        DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
        VppEvent? nextEvent = _vppEvents.NextEvent(nowUtc);
        if (nextEvent == null)
        {
            (_lastPlanEvent, _lastPlanFacts, _lastPlanPrices) = (null, null, null);
            PublishPlanIfDue(null, null, null);
            return VppPlan.Nothing("no event");
        }

        DeviceSettingsDto? settings = await _deviceSettingsPersistence.GetSettingsAsync();
        double floorPercent = settings?.Battery?.MinDischargePercent ?? VppDefaultFloorPercent;
        double exportLimitW = ResolveExportLimitW();
        // The owner's usage boosts count as house draw: one over the event raises what it needs, one before it what is held back.
        List<UsageBoost> boosts = UsageBoosts.Current(settings?.Battery?.UsageBoosts, nowUtc);
        VppBatteryFacts facts = new(_homeBattery.BatteryCapacitykWh, exportLimitW, floorPercent, VppHouseLoadKw, VppMaxChargeKw, boosts,
            ForecastForVpp(nowUtc));
        LogEventSizeOnce(nextEvent, facts);
        List<PricePoint> prices = BuildPricePoints();
        (_lastPlanEvent, _lastPlanFacts, _lastPlanPrices) = (nextEvent, facts, prices);
        PublishPlanIfDue(nextEvent, facts, prices);

        if (!stateOfChargePercent.HasValue)
        {
            return VppPlan.Nothing("battery charge unknown");
        }

        VppPlan plan = VppEventPlanner.Plan(nowUtc, nextEvent, stateOfChargePercent.Value, prices, facts, _timeProvider.LocalTimeZone,
            continuingJustInTimeCharge: _vppJustInTimeCharging);
        if (plan.Action != _previousVppAction)
        {
            _logger.LogInformation("VPP plan: {Action}, {Reason}", plan.Action, plan.Reason);
            _previousVppAction = plan.Action;
        }

        return plan;
    }

    /// <summary>
    /// The planner's forecast of solar and house use as the VPP planner reads it (owner, 2026-12-03: prepare for an event as late
    /// as possible, since the real sun and use are not known). From the newest projection if it is under an hour old; none otherwise,
    /// when the planner falls back to its fixed house draw. The owner's usage boosts are taken out of the use (the planner counts them
    /// itself) and a slot in which the car charges counts as nothing, since the battery does not feed the car and its energy is not
    /// the house's.
    /// </summary>
    private List<VppForecastSlot>? ForecastForVpp(DateTimeOffset nowUtc)
    {
        AutoProjection? projection = _autoPlans.LatestProjection;
        if (projection == null || nowUtc - projection.MadeAt > TimeSpan.FromHours(1))
        {
            return null;
        }

        List<VppForecastSlot> slots = [];
        foreach (AutoSlot slot in projection.Slots)
        {
            DateTimeOffset end = slot.Start.AddHours(slot.Hours);
            if (end <= nowUtc)
            {
                continue;
            }

            if (slot.CarCharging)
            {
                slots.Add(new VppForecastSlot(slot.Start, end, 0, 0));
                continue;
            }

            double load = Math.Max(0, slot.LoadKwh - slot.BoostKwh) * AutoPlanner.LoadMargin;
            slots.Add(new VppForecastSlot(slot.Start, end, slot.SolarKwh * AutoPlanner.SolarMargin, load));
        }

        return slots;
    }

    /// <summary>A joined Power Down running now, and whether it stopped a charge.</summary>
    private sealed record PowerDownNote(PowerDownSession Session, bool StoppedCharge, string? TopUpReason = null);

    /// <summary>The decision record's reason during a joined Power Down.</summary>
    private string DescribePowerDown(PowerDownNote note, BatteryState state, string reason)
    {
        TimeZoneInfo zone = _timeProvider.LocalTimeZone;
        string window = $"Power Down {TimeZoneInfo.ConvertTime(note.Session.Start, zone):HH:mm}-{TimeZoneInfo.ConvertTime(note.Session.End, zone):HH:mm}";
        if (note.StoppedCharge)
        {
            return $"{window}: not charging from the grid";
        }

        if (state == BatteryState.ForceDischarging && note.TopUpReason != null)
        {
            return $"{window}: {note.TopUpReason}";
        }

        if (state == BatteryState.ForceDischarging)
        {
            return $"{window}: exporting at the full {ResolveExportLimitW() / 1000:0.##} kW limit";
        }

        return reason.StartsWith("Power Down", StringComparison.Ordinal) ? reason : $"{window}: {reason}";
    }

    /// <summary>
    /// Starts, keeps or stops the remote control export for this pass, and returns the watts it is trimmed to, or null when the
    /// export (if any) is the inverter's own. It only runs over self-use, so that is what the inverter falls back to; until the
    /// mode reads self-use the trim is decided but nothing is exported by remote control.
    /// </summary>
    private async Task<int?> UpdateRemoteExportAsync(BatteryState desired, BatteryState inverterMode, VppPlan vppPlan, double? soc,
        double floorPercent, DateTimeOffset now)
    {
        if (_remoteExport == null || _powerDown == null)
        {
            return null;
        }

        // With the trim switched off the remote control is left alone, for this house or anyone else using it: only an export of
        // the app's own is still seen off.
        if (!_remoteExport.NeedsAttention && !await _powerDown.TrimEnabledAsync())
        {
            return null;
        }

        int? watts = null;

        // Remote control is not held to the inverter's minimum charge (solax_modbus 2026.01.2), so it is not used without a reading
        // or at the discharge floor; the zones' and the plan's own targets end the export before that.
        if (desired == BatteryState.ForceDischarging && vppPlan.Action != VppPlanAction.Discharge && soc > floorPercent)
        {
            // The reading itself, not the fallback used for sizing: an export must not be set from a guessed limit.
            watts = await _powerDown.TrimmedExportWAsync(now, _homeBattery.MaximumExportRateW);
        }

        if (watts != null && !_remoteExport.CanExport(now))
        {
            watts = null;
        }

        await _remoteExport.UpdateAsync(inverterMode == BatteryState.NormalTOU ? watts : null);

        // It may just have been judged not to have taken.
        if (watts != null && !_remoteExport.CanExport(now))
        {
            watts = null;
        }

        ScheduleRemoteExportWake(desired, watts, now);
        return watts;
    }

    /// <summary>
    /// Another pass in 30 s while a remote control export has to be kept going or seen to stop (the periodic pass is 10 minutes), or,
    /// during any other export, just after the next half hour, when a trimmed time may begin.
    /// </summary>
    private void ScheduleRemoteExportWake(BatteryState desired, int? watts, DateTimeOffset now)
    {
        _remoteExportWake?.Dispose();
        _remoteExportWake = null;

        TimeSpan delay;
        if (watts != null || _remoteExport!.NeedsAttention)
        {
            delay = TimeSpan.FromSeconds(30);
        }
        else if (desired == BatteryState.ForceDischarging && _remoteExport.Available)
        {
            DateTimeOffset nextHalfHour = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero)
                .AddMinutes((Math.Floor(now.UtcDateTime.TimeOfDay.TotalMinutes / 30) + 1) * 30);
            delay = nextHalfHour - now + TimeSpan.FromSeconds(1);
        }
        else
        {
            return;
        }

        _remoteExportWake = _scheduler.Schedule(delay, async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await SetBatteryState("checking the export");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error keeping the remote control export");
            }
        });
    }

    /// <summary>What the top-up decided this pass.</summary>
    private sealed record TopUpOutcome(TopUpStep Step)
    {
        public static TopUpOutcome None { get; } = new(TopUpStep.Idle);
    }

    /// <summary>
    /// The Power Down top-up (owner, 2026-12-15): in each half hour of a joined session, a short force discharge early on so the half hour's net
    /// grid import ends at least 0.05 kWh under Octopus's baseline for it. Samples the grid on every pass and asks for a pass every 15 s while a
    /// session half hour runs. Never throws. It only runs where the owner has no battery action in force, no VPP event or preparation touches the
    /// half hour, the battery is more than 2% above its floor and Never below, the car is not taking anything (its charging paused by the app, or no
    /// car on a surplus mode), and the export diversion guard has not held exports off. The decision is the caller's to apply.
    /// </summary>
    private async Task<TopUpOutcome> UpdatePowerDownTopUpAsync(BatteryState desired, VppPlan vppPlan, double? soc, double floorPercent,
        ResolvedZone? activeZone, bool carCharging, bool carAbsorbsExport, bool carFromQuietCharger, bool exportPaused, bool anOverrideIsInForce)
    {
        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            _topUp.Observe(now, _homeBattery.LivePower);

            PowerDownSession? session = _powerDown?.Running(now);
            if (_powerDown == null || session == null)
            {
                _topUpBlockerLogged = null;
                TopUpStep ended = _topUp.Decide(new TopUpInput(now, false, 0, false, 0, null, false));
                ScheduleTopUpWake(null);
                return new TopUpOutcome(ended);
            }

            DateTimeOffset half = PowerDownTopUpRules.HalfHourStart(now);
            bool enabled = await IsPowerDownTopUpEnabledAsync();
            IReadOnlyList<VppEvent> events = _vppEvents.EventsBetween(half, half.AddMinutes(30)) ?? [];
            bool vppTouches = PowerDownRules.VppExportBetween(events, half, half.AddMinutes(30));
            bool covers = enabled && !vppTouches && session.Start < half.AddMinutes(30) && session.End > half;

            string? blocker = null;
            if (exportPaused)
            {
                blocker = "Exports are held off after one that did not reach the grid";
            }
            else if (anOverrideIsInForce)
            {
                blocker = "A battery action of yours is in force";
            }
            else if (_homeBattery.LivePower is not { GridImportW: not null, GridExportW: not null })
            {
                // Unknown never judges: with no grid reading the half hour cannot be measured.
                blocker = "The grid's live readings are not available";
            }
            else if (vppPlan.Action is VppPlanAction.Hold or VppPlanAction.Charge or VppPlanAction.Discharge
                || (vppPlan.Action == VppPlanAction.Reserve && soc is { } reserved && reserved <= vppPlan.ReservePercent + PowerDownTopUpRules.FloorMarginPercent))
            {
                blocker = "A VPP event is being prepared for";
            }
            else if (soc is not { } charge)
            {
                blocker = "The battery's charge is not known";
            }
            else if (charge <= floorPercent + PowerDownTopUpRules.FloorMarginPercent
                || (activeZone is { Action: BatteryZoneAction.Auto } && charge <= activeZone.NeverBelowPercent + PowerDownTopUpRules.FloorMarginPercent))
            {
                blocker = "The battery is within 2% of its floor";
            }
            else if (carCharging)
            {
                blocker = "The car is charging";
            }
            else if (carAbsorbsExport)
            {
                blocker = carFromQuietCharger
                    ? "The car is plugged in on a surplus mode and its charger is not reporting"
                    : "The car is plugged in on a surplus mode and its charging is not paused";
            }
            else if (desired is not (BatteryState.NormalTOU or BatteryState.Stopped or BatteryState.ForceDischarging))
            {
                blocker = "The battery is charging";
            }

            if (_baselines != null && (_topUpBaselineHalf != half || (!_topUpBaseline.Known && now - _topUpBaselineReadAt >= TimeSpan.FromMinutes(1))))
            {
                _topUpBaseline = _baselines.NetBaseline(half);
                _topUpBaselineHalf = half;
                _topUpBaselineReadAt = now;
            }

            PowerDownBaseline baseline = _baselines != null && _topUpBaselineHalf == half ? _topUpBaseline : new PowerDownBaseline(0, false);
            bool otherExport = desired == BatteryState.ForceDischarging || _trimmedExportW != null;
            TopUpStep step = _topUp.Decide(new TopUpInput(now, covers, baseline.NetKwh, baseline.Known, _homeBattery.MaximumExportRateW, blocker, otherExport));

            if (step.Started)
            {
                _logger.LogInformation(
                    "Power Down top-up: {Reason} (net grid import so far {Net:0.#} Wh, self-use import {Import:0} W, battery on {Charge:0}%)",
                    step.Reason, _topUp.NetKwh * 1000, _topUp.SelfUseImportW, soc);
            }
            else if (step.Ended)
            {
                _logger.LogDebug("Power Down top-up burst ended (net grid import {Net:0.#} Wh)", _topUp.NetKwh * 1000);
            }

            // A blocker is worth one line each time it changes, not one every 15 seconds.
            if (blocker != null && covers && blocker != _topUpBlockerLogged)
            {
                _logger.LogInformation("Power Down top-up not run: {Blocker}", blocker);
            }

            _topUpBlockerLogged = covers ? blocker : null;
            ScheduleTopUpWake(step.CheckAgainIn);
            return new TopUpOutcome(step);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deciding the Power Down top-up export");
            return TopUpOutcome.None;
        }
    }

    private async Task<bool> IsPowerDownTopUpEnabledAsync()
    {
        try
        {
            BatterySettingsDto? battery = (await _deviceSettingsPersistence.GetSettingsAsync())?.Battery;
            return (battery?.PowerDownEnabled ?? true) && (battery?.PowerDownTopUp ?? true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the Power Down top-up setting; taking it as on");
            return true;
        }
    }

    /// <summary>Another pass in a few seconds while a session half hour is being measured or a burst is on.</summary>
    private void ScheduleTopUpWake(TimeSpan? after)
    {
        _topUpWake?.Dispose();
        _topUpWake = null;
        if (after == null)
        {
            return;
        }

        _topUpWake = _scheduler.Schedule(after.Value, async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await SetBatteryState("Power Down top-up");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in the Power Down top-up pass");
            }
        });
    }

    /// <summary>A pass just after the next joined session (Power Down or Power Up) or booked Happy Hour starts or ends, with both plans re-made.</summary>
    private void SchedulePowerDownWake()
    {
        if (_powerDown == null && _happyHours == null)
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset? next = _powerDown?.NextBoundaryAfter(now);
        foreach (DateTimeOffset boundary in (_happyHours?.Booked ?? []).SelectMany(w => new[] { w.Start, w.End })
            .Concat((_happyHours?.PowerUps ?? []).SelectMany(w => new[] { w.Start, w.End })))
        {
            if (boundary > now && (next == null || boundary < next))
            {
                next = boundary;
            }
        }

        if (next == _powerDownWakeAt)
        {
            return;
        }

        _powerDownWake?.Dispose();
        _powerDownWakeAt = next;
        if (next == null)
        {
            return;
        }

        _powerDownWake = _scheduler.Schedule(next.Value - now + TimeSpan.FromSeconds(1), async () =>
        {
            try
            {
                _forceProjection = true;
                _forceAutoPlan = true;
                await SetBatteryState("Octoplus session starting or ending");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling the start or end of an Octoplus session");
            }
        });
    }

    /// <summary>
    /// The inverter's export limit, read live from the entity named in device settings. Falls back to
    /// <see cref="VppDefaultExportLimitW"/> (the owner's 3.68 kW) when it cannot be read: not configured, unavailable, or
    /// zero. That fallback would size every event, and the Auto plan's export cap, for the wrong inverter without a sign,
    /// so it is warned about once per outage, and the return to a live reading is noted.
    /// </summary>
    private double ResolveExportLimitW()
    {
        double live = _homeBattery.MaximumExportRateW;
        if (live > 0)
        {
            if (_exportLimitFallbackLogged)
            {
                _exportLimitFallbackLogged = false;
                _logger.LogInformation("The inverter's export limit reads {ExportLimitW:F0} W again: sizing VPP events and the Auto plan from it", live);
            }

            return live;
        }

        if (!_exportLimitFallbackLogged)
        {
            _exportLimitFallbackLogged = true;
            _logger.LogWarning(
                "The inverter's export limit cannot be read (not configured in device settings, unavailable or 0): assuming {DefaultW:F0} W for VPP events and the Auto plan, which is wrong for any other inverter setting",
                VppDefaultExportLimitW);
        }

        return VppDefaultExportLimitW;
    }

    /// <summary>
    /// Says how big the next event is taken to be, once per event and set of figures, so a wrong size (an export limit
    /// from the fallback, a capacity in the wrong unit, the fixed house draw) can be seen in the log.
    /// </summary>
    private void LogEventSizeOnce(VppEvent vppEvent, VppBatteryFacts facts)
    {
        (DateTimeOffset, double, double) key = (vppEvent.Start, facts.ExportLimitW, facts.CapacityKwh);
        if (_loggedEventSize == key || facts.CapacityKwh <= 0)
        {
            return;
        }

        _loggedEventSize = key;
        double eventKwh = VppEventPlanner.EventEnergyKwh(vppEvent, facts);
        _logger.LogInformation(
            "VPP event {Start:u} for {Hours:F1} h is sized at {EventKwh:F1} kWh above the {Floor:F0}% floor: (export limit {ExportLimitW:F0} W{Fallback} x duration + the house's use then, {HouseSource}) / {Efficiency}, plus a margin of {Margin:F1} kWh, in a {Capacity:F1} kWh battery, so {Required:F0}% is needed at its start{Exceeds}",
            vppEvent.Start, vppEvent.Duration.TotalHours, eventKwh, facts.FloorPercent, facts.ExportLimitW,
            _exportLimitFallbackLogged ? " (fallback, not read)" : string.Empty,
            facts.Forecast != null ? "forecast" : $"{facts.HouseLoadKw:F1} kW assumed", VppEventPlanner.DischargeEfficiency,
            VppEventPlanner.EventNeedKwh(vppEvent, facts) - eventKwh,
            facts.CapacityKwh, VppEventPlanner.RequiredAtStartPercent(vppEvent, facts),
            VppEventPlanner.EventExceedsBattery(vppEvent, facts) ? "; that is more than the battery holds, so it is cut to full" : string.Empty);
    }

    /// <summary>
    /// The prices a plan is made with: <c>Prices</c> are what is charged (today's with any live override laid over them),
    /// <c>Published</c> are Octopus's own rates, which are what a day past the last known one repeats, and are null when no
    /// override is in force (they are then the same as <c>Prices</c>).
    /// </summary>
    internal (IReadOnlyList<PricePoint> Prices, IReadOnlyList<PricePoint>? Published) BuildPlanningPrices()
    {
        List<PricePoint> prices = BuildPricePoints();
        if (_publishedTodaySlots == null)
        {
            return (prices, null);
        }

        List<PricingSlot> published = PricingSlot.ExtendWithNextDay(
            PricingSlot.ExtendWithPreviousDay(_publishedTodaySlots, _cachedPreviousDayPricingSlots), _cachedNextDayPricingSlots);
        return (prices, BuildPricePoints(published));
    }

    /// <summary>The cached pricing slots (yesterday to tomorrow, minutes from today's local midnight) as instants.</summary>
    private List<PricePoint> BuildPricePoints() => BuildPricePoints(GetExtendedPricingSlots());

    private List<PricePoint> BuildPricePoints(List<PricingSlot> extendedSlots)
    {
        TimeZoneInfo zone = _timeProvider.LocalTimeZone;
        DateTime localMidnight = _timeProvider.GetLocalNow().DateTime.Date;
        List<PricePoint> points = [];
        foreach (PricingSlot slot in extendedSlots)
        {
            DateTime local = localMidnight.AddMinutes(slot.TimeMinutes);
            if (zone.IsInvalidTime(local))
            {
                local = local.AddHours(1);
            }

            points.Add(new PricePoint(new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero), slot.ImportPrice, slot.ExportPrice));
        }

        return points;
    }

    /// <summary>
    /// Lays the VPP plan over what the zones decided. During an export event it discharges to the floor, whatever the
    /// zones and the car say; before one it may charge, or stop the battery to keep the reserve.
    /// </summary>
    private BatteryState ApplyVppPlan(VppPlan plan, BatteryState zoneState, BatteryState currentState, double? stateOfChargePercent, bool isCarCharging)
    {
        if (!stateOfChargePercent.HasValue)
        {
            return zoneState;
        }

        double soc = stateOfChargePercent.Value;
        BatteryState idle = isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;

        switch (plan.Action)
        {
            case VppPlanAction.Discharge:
                _vppHolding = false;
                _vppJustInTimeCharging = false;
                if (isCarCharging && plan.Event != null && _vppCarWarnedFor != plan.Event.Start)
                {
                    _logger.LogWarning("The car is charging during a VPP export event: the battery feeds the car first, so little reaches the grid and the event earns less");
                    _vppCarWarnedFor = plan.Event.Start;
                }

                bool keepDischarging = currentState == BatteryState.ForceDischarging && soc > plan.TargetPercent;
                bool startDischarging = soc >= plan.TargetPercent + HysteresisPercent;
                return keepDischarging || startDischarging ? BatteryState.ForceDischarging : idle;

            case VppPlanAction.Charge:
                _vppHolding = false;
                _vppJustInTimeCharging = false;
                if (currentState == BatteryState.ForceCharging ? soc < plan.TargetPercent : soc <= plan.TargetPercent - 1)
                {
                    _vppJustInTimeCharging = plan.JustInTime;
                    return BatteryState.ForceCharging;
                }

                _vppJustInTimeCharging = false;

                // Close enough not to start charging: keep what there is instead.
                return zoneState == BatteryState.ForceCharging ? zoneState : BatteryState.Stopped;

            case VppPlanAction.Hold:
                if (zoneState == BatteryState.ForceCharging)
                {
                    return zoneState;
                }

                _vppHolding = true;
                _vppJustInTimeCharging = false;
                return BatteryState.Stopped;

            case VppPlanAction.Reserve:
                // Having stopped at what the event needs, don't start drawing on it again until a little above it, or
                // the battery would flip between stopped and self-use as the figure shrinks towards the event.
                if (_vppHolding && currentState == BatteryState.Stopped && zoneState != BatteryState.ForceCharging
                    && soc < plan.HoldPercent + HysteresisPercent)
                {
                    return BatteryState.Stopped;
                }

                _vppHolding = false;
                _vppJustInTimeCharging = false;
                return zoneState;

            default:
                _vppHolding = false;
                _vppJustInTimeCharging = false;
                return zoneState;
        }
    }

    /// <summary>
    /// Records a change of commanded state and why, for the battery page's history strip (owner, 2026-12-01). The VPP is
    /// the cause when it changed the zones' decision, or kept an export zone from exporting.
    /// </summary>
    private void RecordDecision(BatteryState state, BatteryState zoneState, VppPlan plan, ResolvedZone? activeZone,
        double zoneOwnTargetPercent, double effectiveTargetPercent, double? soc, bool isCarCharging, PlannedSlot? autoSlot,
        string? overrideReason = null, string? feedInGateReason = null, string? carPauseNote = null, string? neverBelowReason = null,
        string? carReadingNote = null, PowerDownNote? powerDownNote = null, int? trimmedExportW = null, string? exportDiversionNote = null)
    {
        bool vppHeldAnExportZone = activeZone?.Action == BatteryZoneAction.Export && effectiveTargetPercent > zoneOwnTargetPercent
            && soc > zoneOwnTargetPercent && state != BatteryState.ForceDischarging;
        string cause;
        string reason;
        if (overrideReason != null)
        {
            // The owner's action boost (2026-12-02) beats everything else, so it is the cause whatever the others would have said.
            cause = "boost";
            reason = overrideReason;
        }
        else if (state != zoneState || vppHeldAnExportZone)
        {
            cause = "vpp";
            reason = carPauseNote == null ? plan.Reason : $"{plan.Reason} ({carPauseNote})";
        }
        else if (neverBelowReason != null)
        {
            cause = "auto";
            reason = neverBelowReason;
        }
        else if (autoSlot != null)
        {
            cause = "auto";
            reason = feedInGateReason != null
                ? $"Self-use instead of feed-in first: {feedInGateReason}"
                : isCarCharging && autoSlot.Action is AutoAction.SelfUse or AutoAction.Export
                    ? "Battery paused while the car charges"
                    : autoSlot.Reason;
        }
        else if (activeZone is { IsDefault: false })
        {
            cause = "zone";
            string action = activeZone.Action == BatteryZoneAction.Import ? "charge" : "export";
            reason = $"Battery rule: {action} to {effectiveTargetPercent:F0}% between {FormatMinutes(activeZone.StartMinutes)} and {FormatMinutes(activeZone.EndMinutes)}";
        }
        else if (isCarCharging)
        {
            cause = "car";
            reason = "Battery paused while the car charges";
        }
        else
        {
            cause = "default";
            // With Auto as the default, getting here means the plan could not be made (no battery capacity or charge reading).
            reason = activeZone is { IsDefault: true }
                ? "No zone covers this time and no Auto plan could be made: normal self-use"
                : "No battery rule active: normal self-use";
        }

        if (powerDownNote != null && cause is not ("boost" or "vpp"))
        {
            reason = DescribePowerDown(powerDownNote, state, reason);
        }

        if (trimmedExportW is { } watts)
        {
            string trimmed = $"Exporting at {watts / 1000.0:0.##} kW (the limit less {PowerDownRules.PowerDownExportTrimW} W)";
            reason = cause == "boost" ? $"{reason}. {trimmed}" : trimmed;
        }

        if (carReadingNote != null)
        {
            // A reading that is old or that the meter contradicts is being ignored: the record says so, whatever else decided.
            reason = $"{reason} ({carReadingNote})";
        }

        if (exportDiversionNote != null)
        {
            reason = $"{reason} ({exportDiversionNote})";
        }

        BatteryDecisionDto decision = new()
        {
            At = _timeProvider.GetUtcNow().UtcDateTime.ToString("O"),
            State = StateName(state),
            Cause = cause,
            Reason = reason,
            ZoneRuleId = activeZone is { IsDefault: false } ? activeZone.RuleId : null,
            VppEventStart = cause == "vpp" ? plan.Event?.Start.UtcDateTime.ToString("O") : null,
            BatteryPercent = soc
        };

        lock (_pendingDecisions)
        {
            _pendingDecisions.Add(decision);
        }

        _ = FlushDecisionsAsync();
    }

    private static string FormatMinutes(int minutes) => $"{minutes % 1440 / 60:00}:{minutes % 60:00}";

    private async Task FlushDecisionsAsync()
    {
        if (string.IsNullOrEmpty(_webConfiguration.HouseId))
        {
            return;
        }

        List<BatteryDecisionDto> toSend;
        lock (_pendingDecisions)
        {
            if (_pendingDecisions.Count == 0)
            {
                return;
            }

            toSend = [.. _pendingDecisions];
            _pendingDecisions.Clear();
        }

        if (!await _decisionApi.PostDecisionsAsync(_webConfiguration.HouseId, toSend))
        {
            // Kept for the next change; a short gap in a history strip is all that is lost if the app restarts first.
            lock (_pendingDecisions)
            {
                _pendingDecisions.InsertRange(0, toSend.TakeLast(100));
            }
        }
    }

    /// <summary>
    /// Publishes the reserve and hold levels from now to the next event, for the chart: when the event changes, and at
    /// most every 15 minutes while one is coming (the levels fall as the event nears). Once there is no event, publishes
    /// an empty plan once.
    /// </summary>
    private void PublishPlanIfDue(VppEvent? nextEvent, VppBatteryFacts? facts, IReadOnlyList<PricePoint>? prices)
    {
        if (string.IsNullOrEmpty(_webConfiguration.HouseId))
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset? eventStart = nextEvent?.Start;
        // A plan is published when anything can be Auto: a drawn Auto zone or, with the default Auto, the gaps.
        AutoPlan? auto = _currentRules.DefaultBehaviour == BatteryDefaultBehaviour.Auto
            || _currentRules.Rules.Any(r => r.Action == BatteryZoneAction.Auto) ? _autoPlans.Latest : null;
        bool changed = eventStart != _publishedPlanEventStart;
        bool autoChanged = auto != _publishedAutoPlan
            && (auto == null || _publishedAutoPlan == null || now - _publishedPlanAt >= TimeSpan.FromMinutes(5));
        bool stale = eventStart != null && now - _publishedPlanAt >= TimeSpan.FromMinutes(15);

        // An edit that moves an Auto zone changes which points may be drawn, so it cannot wait for the next 15 minutes.
        string autoZonesKey = AutoZonesKey(_resolvedZones);
        bool zonesChanged = eventStart != null && autoZonesKey != _publishedAutoZonesKey;

        // The projection is re-made at most every 15 minutes, so a new one is always worth publishing.
        AutoProjection? projection = _autoPlans.LatestProjection;
        bool projectionChanged = projection != _publishedProjection;
        InverterStatusDto? inverter = BuildInverterStatus();
        string? inverterKey = InverterKey(inverter);
        // Sent once after a start (at the end of the first pass, once the Auto plan and projection exist, so the stored plan
        // is not replaced by an empty one), so a warning left by an earlier run is cleared when the inverter is fine now.
        bool inverterChanged = _inverterPublishReady && inverterKey != _publishedInverterKey;
        // The tuning status is a new object whenever the factors, the measured days or the switches change (rare: about once a day).
        ForecastTuningDto? tuning = _forecastTuning?.Status;
        bool tuningChanged = tuning != _publishedTuning;
        // Octoplus sessions are drawn whether or not there is an event or an Auto zone. Held back like the inverter warning until the
        // first pass has made the plan and projection, so the stored plan is not replaced by an emptier one.
        List<OctoplusSessionDto> sessions = BuildSessions();
        string sessionsKey = string.Join(";", sessions.Select(s => $"{s.Kind}|{s.Start}|{s.End}|{s.PointsPerKwh}|{s.Joined}"));
        bool sessionsChanged = _inverterPublishReady && sessionsKey != _publishedSessionsKey;
        if (!changed && !autoChanged && !stale && !projectionChanged && !inverterChanged && !zonesChanged && !tuningChanged && !sessionsChanged)
        {
            return;
        }

        _publishedSessionsKey = sessionsKey;

        _publishedTuning = tuning;
        _publishedAutoZonesKey = autoZonesKey;
        _publishedInverterKey = inverterKey;
        _publishedPlanEventStart = eventStart;
        _publishedPlanAt = now;
        _publishedAutoPlan = auto;
        _publishedProjection = projection;

        BatteryPlanDto plan = new() { GeneratedAt = now.UtcDateTime.ToString("O"), Inverter = inverter, Tuning = tuning, Sessions = sessions };
        if (auto != null && _homeBattery.BatteryCapacitykWh > 0)
        {
            double capacity = _homeBattery.BatteryCapacitykWh;
            plan.Slots = [.. auto.Slots.Select(s => new BatteryPlanSlotDto
            {
                At = s.Start.UtcDateTime.ToString("O"),
                Hours = Math.Round(s.Hours, 3),
                Action = ProjectionPoints.ActionName(s.Action),
                SocPercent = Math.Round(s.SocEndKwh / capacity * 100, 1),
                SolarKwh = Math.Round(s.SolarKwh, 3),
                LoadKwh = Math.Round(s.LoadKwh, 3),
                ImportKwh = Math.Round(s.ImportKwh, 3),
                ExportKwh = Math.Round(s.ExportKwh, 3),
                ClippedKwh = Math.Round(s.ClippedKwh, 3),
                Reason = s.Reason
            })];
        }
        if (projection != null && _homeBattery.BatteryCapacitykWh > 0)
        {
            plan.Projection = ProjectionPoints.Hourly(projection, _homeBattery.BatteryCapacitykWh);
        }

        // Where the projection's weather was for, by town name only, so a wrong home location shows on the page
        plan.Weather = projection != null ? PlaceNames.Describe(projection.Sunlight) : null;

        // The planned smart charges the plan prices at the cheap rate, for the page's dashed "planned car charge" line
        plan.DispatchPrices = projection?.DispatchPrices is { Count: > 0 } dispatchPrices ? [.. dispatchPrices] : [];

        if (nextEvent != null && facts != null && prices != null)
        {
            plan.Event = new VppEventDto
            {
                Start = nextEvent.Start.UtcDateTime.ToString("O"),
                End = nextEvent.End.UtcDateTime.ToString("O"),
                Direction = nextEvent.Direction == VppEventDirection.Export ? "export" : "import",
                OptedOut = nextEvent.OptedOut
            };
            plan.EventExceedsBattery = VppEventPlanner.EventExceedsBattery(nextEvent, facts);
            plan.Points = [.. ChartPoints(VppEventPlanner.Forecast(now, nextEvent, prices, facts, TimeSpan.FromMinutes(15)), nextEvent.Start)
                .Select(p => new BatteryPlanPointDto
                {
                    At = p.At.UtcDateTime.ToString("O"),
                    ReservePercent = Math.Round(p.ReservePercent, 1),
                    HoldPercent = Math.Round(p.HoldPercent, 1),
                    ReserveCapped = p.ReserveCapped
                })];
        }

        _ = _decisionApi.PostPlanAsync(_webConfiguration.HouseId, plan);
    }

    /// <summary>The Octoplus sessions the battery page draws, from the earliest.</summary>
    private List<OctoplusSessionDto> BuildSessions()
    {
        static OctoplusSessionDto Session(string kind, DateTimeOffset start, DateTimeOffset end, int? points, bool joined) =>
            new() { Kind = kind, Start = start.UtcDateTime.ToString("O"), End = end.UtcDateTime.ToString("O"), PointsPerKwh = points, Joined = joined };

        return
        [
            .. (_powerDown?.Sessions ?? []).Select(s => Session("powerDown", s.Start, s.End, s.PointsPerKwh, s.Joined))
                .Concat((_happyHours?.PowerUps ?? []).Select(w => Session("powerUp", w.Start, w.End, null, true)))
                .Concat((_happyHours?.Booked ?? []).Select(w => Session("happyHour", w.Start, w.End, null, true)))
                .OrderBy(s => s.Start, StringComparer.Ordinal)
        ];
    }

    /// <summary>
    /// The reserve and hold points worth drawing: only where <see cref="ApplyVppPlan"/> can act, which is outside Auto
    /// (a drawn Auto zone, or the default Auto in the gaps: <see cref="IsAutoAt(List{ResolvedZone}, ResolvedZone?, int)"/>). Inside it, the Auto plan prepares for an event itself and the overlay only adds the discharge during it, so
    /// a reserve line there would claim an aim the battery is not following (2026-12-02: a house in Auto saw a flat
    /// dashed 100% all day and thought the planner was aiming for a full battery). An event that starts in an Auto zone
    /// gets no points at all; the stretches before it that fall in a manual zone keep theirs.
    /// </summary>
    private List<VppForecastPoint> ChartPoints(List<VppForecastPoint> points, DateTimeOffset eventStart)
    {
        List<ResolvedZone>? zones = _resolvedZones;
        if (zones == null)
        {
            return points;
        }

        TimeZoneInfo zone = _timeProvider.LocalTimeZone;
        ResolvedZone? defaultZone = DefaultZone(_currentRules);
        bool InAuto(DateTimeOffset at)
        {
            DateTime local = TimeZoneInfo.ConvertTime(at, zone).DateTime;
            return IsAutoAt(zones, defaultZone, local.Hour * 60 + local.Minute);
        }

        return InAuto(eventStart) ? [] : [.. points.Where(p => !InAuto(p.At))];
    }

    /// <summary>
    /// The Auto zones' times and the default for the gaps, to notice that the rules changed which stretches the plan's
    /// points may cover.
    /// </summary>
    private string AutoZonesKey(List<ResolvedZone>? zones) =>
        (zones == null ? string.Empty : string.Join(",", zones.Where(z => z.Action == BatteryZoneAction.Auto).Select(z => $"{z.StartMinutes}-{z.EndMinutes}")))
        + $"|{_currentRules.DefaultBehaviour}:{_currentRules.DefaultAutoMinPercent}";

    /// <summary>
    /// The Auto plan's slot for now. Slots outside Auto follow the battery rule there (no rule: the default, which is
    /// self-use or Auto); the Auto zone's target (or the default's) is the least charge the plan keeps.
    /// </summary>
    private async Task<PlannedSlot?> GetAutoSlotAsync(ResolvedZone autoZone, List<ResolvedZone> zones, ResolvedZone? defaultZone, double soc, BatteryState state,
        bool isCarCharging, bool carAbsorbsExport, bool force)
    {
        double capacity = _homeBattery.BatteryCapacitykWh;
        if (capacity <= 0)
        {
            return null;
        }

        DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
        DateTime localMidnight = _timeProvider.GetLocalNow().DateTime.Date;
        (double floor, double? softTarget) = NeverBelowGuard.PlanLevels(autoZone.TargetPercent > 0 ? autoZone.TargetPercent : VppDefaultFloorPercent,
            autoZone.NeverBelowPercent);
        AutoAction current = ToAutoAction(state);

        double exportLimitW = ResolveExportLimitW();
        (IReadOnlyList<PricePoint> Prices, IReadOnlyList<PricePoint>? Published) planningPrices = BuildPlanningPrices();
        AutoPlanRequest request = new(nowUtc, soc, current, floor, planningPrices.Prices, _vppEvents.EventsBetween(nowUtc, nowUtc.AddDays(2)),
            local => RuleAt(zones, capacity, localMidnight, local, defaultZone), isCarCharging, capacity, exportLimitW, VppMaxChargeKw, AutoDischargeKw, planningPrices.Published,
            PauseCarForVpp: _carPause != null && await _carPause.IsActiveAsync(), CarAbsorbsExport: carAbsorbsExport, TargetPercent: softTarget,
            MaxPercent: NeverBelowGuard.PlanMaxPercent(autoZone.MaxPercent, floor, softTarget));
        AutoPlan? plan = await _autoPlans.GetPlanAsync(request, force);
        PublishPlanIfDue(_lastPlanEvent, _lastPlanFacts, _lastPlanPrices);
        return plan?.First;
    }

    /// <summary>
    /// The battery rule in force at a local time, for slots the planner may not choose freely: an Auto zone is free, a
    /// charge or export zone a target, no zone the default: self-use, or free when the owner chose Auto for the gaps
    /// (<paramref name="defaultZone"/>, null for self-use). Minutes wrap at midnight, so the zones repeat every day, which is
    /// how far past the days Octopus has published rates for the projection reads them.
    /// </summary>
    internal static SlotRule RuleAt(List<ResolvedZone> zones, double capacityKwh, DateTime localMidnight, DateTime local,
        ResolvedZone? defaultZone = null)
    {
        int minute = (int)Math.Floor((local - localMidnight).TotalMinutes) % 1440;
        ResolvedZone? zone = ZoneAt(zones, defaultZone, minute < 0 ? minute + 1440 : minute);
        return zone?.Action switch
        {
            BatteryZoneAction.Auto => new SlotRule.Free(),
            BatteryZoneAction.Import => new SlotRule.ChargeTo(capacityKwh * zone.TargetPercent / 100),
            BatteryZoneAction.Export => new SlotRule.ExportTo(capacityKwh * zone.TargetPercent / 100),
            _ => new SlotRule.SelfUseOnly(),
        };
    }

    internal static AutoAction ToAutoAction(BatteryState state) => state switch
    {
        BatteryState.ForceCharging => AutoAction.Charge,
        BatteryState.ForceDischarging => AutoAction.Export,
        BatteryState.Stopped => AutoAction.Hold,
        BatteryState.FeedInPriority => AutoAction.FeedIn,
        _ => AutoAction.SelfUse,
    };

    /// <summary>
    /// The least charge the projection keeps: the active Auto zone's target, or else the highest of the Auto zones' (one
    /// floor serves the whole plan), or with no Auto zone the inverter's own minimum.
    /// </summary>
    internal static double ProjectionFloorPercent(List<ResolvedZone> zones, ResolvedZone? activeZone, double? minDischargePercent,
        ResolvedZone? defaultZone = null) => ProjectionLevels(zones, activeZone, minDischargePercent, defaultZone).Target;

    /// <summary>
    /// The levels the projection plans with (the same zone's as <see cref="ProjectionFloorPercent"/> picks): the soft <c>Target</c> it aims
    /// to keep and the hard <c>Floor</c> it never plans under (the zone's "Never below", or the target where that is off or there is no
    /// Auto zone), as <see cref="NeverBelowGuard.PlanLevels"/> says.
    /// </summary>
    internal static (double Floor, double Target) ProjectionLevels(List<ResolvedZone> zones, ResolvedZone? activeZone, double? minDischargePercent,
        ResolvedZone? defaultZone = null)
    {
        (double Floor, double Target) Levels(ResolvedZone zone, double target)
        {
            (double floor, double? soft) = NeverBelowGuard.PlanLevels(target, zone.NeverBelowPercent);
            return (floor, soft ?? floor);
        }

        if (activeZone?.Action == BatteryZoneAction.Auto && activeZone.TargetPercent > 0)
        {
            return Levels(activeZone, activeZone.TargetPercent);
        }

        // The default Auto counts as an Auto zone wherever it applies, which is only if some time is left uncovered.
        List<ResolvedZone> autoZones = [.. zones.Where(z => z.Action == BatteryZoneAction.Auto)];
        if (defaultZone != null && HasUncoveredTime(zones))
        {
            autoZones.Add(defaultZone);
        }
        if (autoZones.Count > 0)
        {
            ResolvedZone top = autoZones.OrderByDescending(z => z.TargetPercent).First();
            double highest = top.TargetPercent > 0 ? top.TargetPercent : VppDefaultFloorPercent;
            return Levels(top, highest);
        }

        double inverterMinimum = minDischargePercent ?? VppDefaultFloorPercent;
        return (inverterMinimum, inverterMinimum);
    }

    /// <summary>
    /// The "Aim no higher than" of the Auto zone <see cref="ProjectionLevels"/> takes its levels from (the active one, else the highest
    /// target's, the default for the gaps counting where it applies), so one zone serves the whole plan. 100 (no limit) with no Auto zone.
    /// </summary>
    internal static int ProjectionMaxPercent(List<ResolvedZone> zones, ResolvedZone? activeZone, ResolvedZone? defaultZone = null)
    {
        if (activeZone?.Action == BatteryZoneAction.Auto && activeZone.TargetPercent > 0)
        {
            return activeZone.MaxPercent;
        }

        List<ResolvedZone> autoZones = [.. zones.Where(z => z.Action == BatteryZoneAction.Auto)];
        if (defaultZone != null && HasUncoveredTime(zones))
        {
            autoZones.Add(defaultZone);
        }

        return autoZones.Count > 0 ? autoZones.OrderByDescending(z => z.TargetPercent).First().MaxPercent : BatteryZoneRules.DefaultAutoMaxPercentFallback;
    }

    /// <summary>
    /// Makes the 7-day projection (owner, 2026-12-02), whether or not there is an Auto zone: the planner run from the
    /// real charge over the forecast solar and use, the prices, Octopus's planned dispatches, VPP export events, and the
    /// zone rules as they would apply, so it shows Auto's behaviour where there is an Auto zone and what the manual rules
    /// will do elsewhere. Nothing here may stop the battery being controlled.
    /// </summary>
    private async Task UpdateProjectionAsync(List<ResolvedZone> zones, ResolvedZone? defaultZone, ResolvedZone? activeZone, double? soc, BatteryState state,
        bool isCarCharging, bool carAbsorbsExport, bool force)
    {
        try
        {
            double capacity = _homeBattery.BatteryCapacitykWh;
            if (capacity <= 0 || !soc.HasValue)
            {
                return;
            }

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
            DateTime localMidnight = _timeProvider.GetLocalNow().DateTime.Date;
            DeviceSettingsDto? settings = await _deviceSettingsPersistence.GetSettingsAsync();
            (double floorPercent, double targetPercent) = ProjectionLevels(zones, activeZone, settings?.Battery?.MinDischargePercent, defaultZone);
            double exportLimitW = ResolveExportLimitW();
            (IReadOnlyList<PricePoint> Prices, IReadOnlyList<PricePoint>? Published) planningPrices = BuildPlanningPrices();

            // The events up to the end of the projection's last day, with a day to spare for the offset.
            AutoPlanRequest request = new(nowUtc, soc.Value, ToAutoAction(state), floorPercent, planningPrices.Prices,
                _vppEvents.EventsBetween(nowUtc, nowUtc.AddDays(AutoPlanService.ProjectionDays + 1)),
                local => RuleAt(zones, capacity, localMidnight, local, defaultZone), isCarCharging, capacity, exportLimitW, VppMaxChargeKw, AutoDischargeKw, planningPrices.Published,
            PauseCarForVpp: _carPause != null && await _carPause.IsActiveAsync(), CarAbsorbsExport: carAbsorbsExport,
            TargetPercent: targetPercent > floorPercent ? targetPercent : null,
            MaxPercent: NeverBelowGuard.PlanMaxPercent(ProjectionMaxPercent(zones, activeZone, defaultZone), floorPercent, targetPercent > floorPercent ? targetPercent : null));
            AutoProjection? projection = await _autoPlans.GetProjectionAsync(request, force);
            if (projection != null)
            {
                PublishPlanIfDue(_lastPlanEvent, _lastPlanFacts, _lastPlanPrices);
                StoreForecastSnapshotsIfDue(projection, capacity);

                // Measuring last night's forecasts and tuning from them: never awaited, so it can never delay a command.
                if (_forecastTuning != null)
                {
                    _ = _forecastTuning.RunAsync(_autoPlans, nowUtc);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not make the battery projection");
        }
    }

    // Local days whose prediction the Functions app is known to hold, and the upload in flight and when it last failed.
    private readonly HashSet<DateOnly> _forecastSnapshotsStored = [];
    private bool _forecastSnapshotUploading;
    private DateTimeOffset _forecastSnapshotFailedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Keeps the prediction made for each local day (owner, 2026-12-02), so the battery page can compare it with what
    /// happened: tomorrow's from <see cref="ForecastSnapshots.SnapshotHour"/> this evening, and today's if there is none yet
    /// (so a restart still records one). The Functions app keeps the first it is given per day, so repeating after a
    /// restart is harmless. Never awaited by the control pass: a failed upload is tried again after five minutes.
    /// </summary>
    private void StoreForecastSnapshotsIfDue(AutoProjection projection, double capacityKwh)
    {
        if (string.IsNullOrEmpty(_webConfiguration.HouseId) || _forecastSnapshotUploading)
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (now - projection.MadeAt > ForecastSnapshots.MaximumProjectionAge
            || now - _forecastSnapshotFailedAt < ForecastSnapshots.RetryAfter)
        {
            return;
        }

        TimeZoneInfo zone = _timeProvider.LocalTimeZone;
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        _forecastSnapshotsStored.RemoveWhere(day => day < today);

        List<ForecastSnapshotDto> snapshots = [];
        List<BatteryProjectionPointDto>? points = null;
        foreach (DateOnly day in ForecastSnapshots.DaysDue(now, zone, _forecastSnapshotsStored))
        {
            points ??= ProjectionPoints.Hourly(projection, capacityKwh);
            ForecastSnapshotDto? snapshot = ForecastSnapshots.Build(day, points, projection.MadeAt, zone, projection.Sunlight);
            if (snapshot == null)
            {
                // Nothing of the day is left to predict (it is over), so there is nothing to wait for.
                _forecastSnapshotsStored.Add(day);
                continue;
            }

            snapshots.Add(snapshot);
        }

        if (snapshots.Count == 0)
        {
            return;
        }

        _forecastSnapshotUploading = true;
        _ = UploadForecastSnapshotsAsync(snapshots, now);
    }

    private async Task UploadForecastSnapshotsAsync(List<ForecastSnapshotDto> snapshots, DateTimeOffset startedAt)
    {
        try
        {
            foreach (ForecastSnapshotDto snapshot in snapshots)
            {
                if (await _decisionApi.PostForecastSnapshotAsync(_webConfiguration.HouseId, snapshot))
                {
                    _forecastSnapshotsStored.Add(DateOnly.ParseExact(snapshot.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture));
                }
                else
                {
                    _forecastSnapshotFailedAt = startedAt;
                }
            }
        }
        catch (Exception ex)
        {
            _forecastSnapshotFailedAt = startedAt;
            _logger.LogWarning(ex, "Could not store the battery forecast snapshot");
        }
        finally
        {
            _forecastSnapshotUploading = false;
        }
    }

    /// <summary>
    /// Keeps the inverter out of "Feedin Priority" unless it is safe (owner, 2026-12-03: never import at an expensive time): in that
    /// mode it grid-charges below its upper limit and does not cover the house from the battery, so the plan's wish is only
    /// carried out while the live readings say it would not import (<see cref="FeedInGate"/>). Otherwise self-use, which is
    /// always safe, and after leaving because the house outgrew the sun, not again for <see cref="FeedInGate.ReentryDelay"/>.
    /// While it is on, a look every <see cref="FeedInGate.RecheckEvery"/>, since an import only shows to someone looking.
    /// </summary>
    private BatteryState ApplyFeedInGate(BatteryState wanted, BatteryState current, double? soc, bool isCarCharging, out string? reason)
    {
        reason = null;
        if (wanted != BatteryState.FeedInPriority)
        {
            return wanted;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        bool wasOn = current == BatteryState.FeedInPriority;
        FeedInVerdict verdict = FeedInGate.Check(_homeBattery.LivePower, soc, wasOn);
        if (verdict.Allowed && now >= _feedInBlockedUntil)
        {
            ScheduleFeedInWake();
            return wanted;
        }

        if (wasOn && !verdict.Allowed)
        {
            _feedInBlockedUntil = now + FeedInGate.ReentryDelay;
        }

        reason = verdict.Allowed
            ? $"feed-in first is paused until {TimeZoneInfo.ConvertTime(_feedInBlockedUntil, _timeProvider.LocalTimeZone):HH:mm}, after the house outgrew the sun"
            : verdict.Reason;
        if (!wasOn)
        {
            _logger.LogDebug("Not putting the inverter in feed-in priority: {Reason}", reason);
        }
        else
        {
            _logger.LogInformation("Leaving feed-in priority for self-use: {Reason}", reason);
        }

        return isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU;
    }

    private void ScheduleFeedInWake()
    {
        _feedInWake?.Dispose();
        _feedInWake = _scheduler.Schedule(FeedInGate.RecheckEvery, async () =>
        {
            if (_shutdownService.ShutdownToken.IsCancellationRequested) return;
            try
            {
                await SetBatteryState("checking feed-in priority");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking feed-in priority");
            }
        });
    }

    /// <summary>
    /// A battery state's name, written out. The decision history and the log stored "2" and "from 4 to 2" for a ForceDischarging
    /// that followed a FeedInPriority at 08:20:36 on 2026-12-03 although <c>Enum.ToString()</c> gives names everywhere else in
    /// the app; the cause was not found (HOME-ASSISTANT.md gotcha 52), so the names no longer depend on it.
    /// </summary>
    internal static string StateName(BatteryState state) => state switch
    {
        BatteryState.NormalTOU => nameof(BatteryState.NormalTOU),
        BatteryState.ForceCharging => nameof(BatteryState.ForceCharging),
        BatteryState.ForceDischarging => nameof(BatteryState.ForceDischarging),
        BatteryState.Stopped => nameof(BatteryState.Stopped),
        BatteryState.FeedInPriority => nameof(BatteryState.FeedInPriority),
        BatteryState.Unknown => nameof(BatteryState.Unknown),
        _ => $"Unknown({(int)state})",
    };

    /// <summary>The inverter's own limit on discharge (SolaX X1-IES-8.0kW).</summary>
    internal const double AutoDischargeKw = 8.0;

    /// <summary>An Auto action as a battery state. The battery never feeds the car: while it charges, only charging or stopping.</summary>
    internal static BatteryState ToBatteryState(AutoAction action, bool isCarCharging) => action switch
    {
        AutoAction.Charge => BatteryState.ForceCharging,
        AutoAction.Hold => BatteryState.Stopped,
        AutoAction.Export => isCarCharging ? BatteryState.Stopped : BatteryState.ForceDischarging,
        AutoAction.FeedIn => isCarCharging ? BatteryState.Stopped : BatteryState.FeedInPriority,
        _ => isCarCharging ? BatteryState.Stopped : BatteryState.NormalTOU,
    };

    /// <summary>Re-evaluates at the next event's start and end, so an event does not wait for the 10-minute check.</summary>
    private void ScheduleVppTriggers()
    {
        foreach (IDisposable trigger in _vppTriggers)
        {
            trigger.Dispose();
        }

        _vppTriggers.Clear();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        VppEvent? next = _vppEvents.NextEvent(now);
        if (next == null)
        {
            return;
        }

        foreach ((DateTimeOffset at, string trigger) in new[] { (next.Start, "VPP event starting"), (next.End, "VPP event ending") })
        {
            if (at <= now)
            {
                continue;
            }

            _vppTriggers.Add(_scheduler.Schedule(at - now + TimeSpan.FromSeconds(1), async () =>
            {
                try
                {
                    await SetBatteryState(trigger);
                    if (trigger == "VPP event ending")
                    {
                        ScheduleVppTriggers();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error at a VPP event boundary");
                }
            }));
        }
    }

    internal async Task ReactToRateChangeAsync(double? newImportRate)
    {
        if (newImportRate == null || _cachedImportRates.Count == 0)
        {
            await RefreshRatesAsync();
            return;
        }

        try
        {
            // Sensor reports in £/kWh, pricing slots use p/kWh — convert to pence
            double sensorPencePerKwh = newImportRate.Value * 100;

            DateTime now = _timeProvider.GetLocalNow().DateTime;
            int currentMinutes = now.Hour * 60 + now.Minute;

            List<PricingSlot> slots = CompleteToday(PricingSlot.FromEnergyRatesExact(_cachedImportRates, _cachedExportRates, now), now);

            // Home Assistant's half hours know where a smart-charge dispatch stops; the published rates do not.
            List<EnergyRate>? dispatchAwareRates = await _ratesReader.GetDispatchAwareImportRatesAsync(
                now.Date.ToUniversalTime(), now.Date.AddDays(2).ToUniversalTime());
            int overrideEndMinutes = PriceAnalysis.DetermineOverrideEndMinutes(
                _cachedImportRates, now, sensorPencePerKwh, dispatchAwareRates: dispatchAwareRates);

            _activeOverride = new ActiveRateOverride(currentMinutes, overrideEndMinutes, sensorPencePerKwh, now.Date);
            _publishedTodaySlots = PricingSlot.CopyOf(slots);
            _cachedPricingSlots = ApplyRateOverride(slots, currentMinutes, overrideEndMinutes, sensorPencePerKwh);

            List<ResolvedZone> resolvedZones = BatteryZoneResolver.ResolveAllZones(_currentRules, GetExtendedPricingSlots());
            _logger.LogInformation(
                "Applied rate override {NewRate}p/kWh: override minutes {Start}-{End}, {ZoneCount} zones resolved",
                sensorPencePerKwh, currentMinutes, overrideEndMinutes, resolvedZones.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply rate override, falling back to full rate refresh");
            await RefreshRatesAsync();
        }
    }

    internal static List<PricingSlot> ApplyRateOverride(
        List<PricingSlot> slots, int startMinutes, int endMinutes, double sensorImportRate)
    {
        // With no published slots there is nothing to lay a rate over, and building slots from nothing would price the
        // export (and the rate the override reverts to) at 0: leave it, the next refresh brings the published rates.
        if (slots.Count == 0)
        {
            return slots;
        }

        // Capture published rates as values before any mutations to avoid
        // the reference bug where publishedAtEnd and existingAtStart are the same object
        double exportAtStart = slots
            .Where(s => s.TimeMinutes <= startMinutes)
            .LastOrDefault()?.ExportPrice ?? 0;

        PricingSlot? publishedAtEnd = slots
            .Where(s => s.TimeMinutes <= endMinutes)
            .LastOrDefault();
        double revertImportPrice = publishedAtEnd?.ImportPrice ?? 0;
        double revertExportPrice = publishedAtEnd?.ExportPrice ?? 0;

        // Remove any published boundaries inside the override window
        slots.RemoveAll(s => s.TimeMinutes > startMinutes && s.TimeMinutes < endMinutes);

        // Insert override start data point
        PricingSlot? existingAtStart = slots.FirstOrDefault(s => s.TimeMinutes == startMinutes);
        if (existingAtStart != null)
        {
            existingAtStart.ImportPrice = sensorImportRate;
        }
        else
        {
            slots.Add(new PricingSlot
            {
                TimeMinutes = startMinutes,
                ImportPrice = sensorImportRate,
                ExportPrice = exportAtStart
            });
        }

        // Insert revert data point (back to published rate)
        if (endMinutes < 1440)
        {
            PricingSlot? existingAtEnd = slots.FirstOrDefault(s => s.TimeMinutes == endMinutes);
            if (existingAtEnd == null)
            {
                slots.Add(new PricingSlot
                {
                    TimeMinutes = endMinutes,
                    ImportPrice = revertImportPrice,
                    ExportPrice = revertExportPrice
                });
            }
        }

        return slots.OrderBy(s => s.TimeMinutes).ToList();
    }

    /// <summary>
    /// Mark the service as already initialized, skipping the startup sequence.
    /// Used by tests that pre-configure rules and rates directly.
    /// </summary>
    internal void MarkAsInitialized() => _initialized = true;

    /// <summary>
    /// Inject rules for testing, bypassing the persistence service.
    /// </summary>
    internal void SetCurrentRules(BatteryZoneRules rules)
    {
        _currentRules = rules;
    }

    /// <summary>
    /// Inject cached rates and rebuild pricing slots for testing.
    /// </summary>
    internal void SetCachedRates(List<EnergyRate> importRates, List<EnergyRate> exportRates)
    {
        _cachedImportRates = importRates;
        _cachedExportRates = exportRates;
    }

    /// <summary>
    /// Inject cached pricing slots directly for testing.
    /// </summary>
    internal void SetCachedPricingSlots(List<PricingSlot> slots)
    {
        _cachedPricingSlots = slots;
        _publishedTodaySlots = null;
    }

    /// <summary>
    /// Inject cached next-day pricing slots for testing cross-midnight zone detection.
    /// </summary>
    internal void SetCachedNextDayPricingSlots(List<PricingSlot> slots)
    {
        _cachedNextDayPricingSlots = slots;
    }

    /// <summary>
    /// Inject cached previous-day pricing slots for testing cross-midnight zone detection.
    /// </summary>
    internal void SetCachedPreviousDayPricingSlots(List<PricingSlot> slots)
    {
        _cachedPreviousDayPricingSlots = slots;
    }

    /// <summary>
    /// Clear previous state tracking so the next SetBatteryState call is guaranteed to evaluate.
    /// </summary>
    internal void ResetChangeDetection()
    {
        _previousUnitPriceRate = null;
        _previousHomeBatteryChargePct = null;
        _previousIsCarCharging = false;
        _previousActiveZoneRuleId = null;
        _previousIsBatteryAtTarget = false;
        _previousBatteryState = BatteryState.Unknown;
        _graduatedInitialPercent = null;
        _activeOverride = null;
    }

    /// <summary>
    /// Pre-set the graduated zone state for testing, so the service treats the zone as already entered
    /// with the given initial battery percent, bypassing the automatic capture on first evaluation.
    /// </summary>
    internal void SetGraduatedZoneState(string zoneRuleId, double initialPercent)
    {
        _previousActiveZoneRuleId = zoneRuleId;
        _graduatedInitialPercent = initialPercent;
    }
}
