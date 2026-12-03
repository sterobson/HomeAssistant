using HomeAssistant.apps;
using HomeAssistant.Devices.Batteries;
using HomeAssistant.Devices.Meters;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Climate;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Climate;

internal partial class HeatingControlService
{
    private readonly IScheduler _scheduler;
    private readonly ILogger<HeatingControlService> _logger;
    private readonly IHomeBattery _homeBattery;
    private readonly IElectricityMeter _electricityMeter;
    private readonly IPresenceService _presenceService;
    private readonly TimeProvider _timeProvider;
    private readonly IHaContext _ha;
    private readonly INamedEntities _namedEntities;
    private readonly ISchedulePersistenceService _schedulePersistence;
    private readonly IRoomStatePersistenceService _statePersistence;
    private readonly IDeviceSettingsPersistenceService _deviceSettings;
    private const int _recheckEveryXMinutes = 5;
    internal const double HysteresisOffset = 0.2;
    // A valve is opened by setting it ValveCommandOffset above its own reading and shut by setting it that far below.
    internal const double ValveCommandOffset = 5;
    // A valve counts as open only while its setpoint is at least this far above its own reading. Ten days of recorder
    // history (to 2026-11-15) had every TRV heating whenever its setpoint was 1 °C or more above its reading, 62% of the
    // time at 0.5-1 °C and 8% at 0-0.5 °C; below its reading it never heated. Without the margin, a valve shut at
    // reading - 5 in a warm room read as open once the room had cooled 5 °C, so it was never sent open again: den
    // radiator 1 sat idle at 18 °C against its 17.3 °C reading for 5 hours while the den called for heat
    // (HOME-ASSISTANT.md gotcha 39).
    internal const double ValveOpenMargin = 1.5;
    // The boiler is switched on once the rooms with a radiator valve are, between them, this many
    // degrees Celsius short of their targets, and off again only when none is short at all.
    internal const double BoilerDeficitThresholdCelsius = 3;
    // How far ahead a room's target is looked at before the room may help start the boiler (owner, 2026-11-03).
    internal static readonly TimeSpan BoilerStartLookAhead = TimeSpan.FromMinutes(5);
    // Rooms already logged as not counting towards starting the boiler, so each is logged once per spell.
    private readonly HashSet<int> _roomsLoggedAsStoppingSoon = [];
    private readonly Dictionary<int, RoomState> _roomStates = [];
    private bool _hasUploadedState = false;
    // In relay mode, whether the app wants the boiler on, and since when (null when unknown). The relay is put in that
    // state at every check (EnsureBoilerRelayAsync), so it is also what the boiler is doing unless the relay is unavailable.
    // Until 2026-10-31 the boiler was pressed by a fingerbot with no feedback, and this was a belief kept by counting
    // presses, saved across restarts and checked against the radiators. The relay replaced all of that.
    private bool _boilerOn = false;
    private DateTimeOffset? _boilerOnSince = null;
    private bool _hasLoggedRelayUnavailable = false;
    // The last command sent to the relay, so the next pass does not send it again before Home Assistant has reported it.
    private (bool On, DateTimeOffset At)? _lastRelayCommand;
    internal static readonly TimeSpan RelayReportGrace = TimeSpan.FromSeconds(30);

    // Whether the boiler was on when the pass began, before it was decided. A room reaching its target is
    // usually the last one calling, which turns the boiler off in that very pass, and a warm-up that ends that way
    // still had the boiler on right up to the reading that finished it (see WarmUpRates).
    private bool _boilerWasOnAtStartOfPass = false;

    /// <summary>Just over the longest steady-draw rule (the living room TV, Ruth's desk), so a re-evaluation sees it settled.</summary>
    private static readonly TimeSpan PresencePowerSettleDelay =
        (PresenceService.LivingRoomTvSteadyFor > PresenceService.DiningDeskSteadyFor ? PresenceService.LivingRoomTvSteadyFor : PresenceService.DiningDeskSteadyFor)
        + TimeSpan.FromSeconds(1);
    private BoilerControlPath? _lastSeenBoilerControlPath = null;
    private readonly Notifications.IHeatingFacts? _heatingFacts;
    private static readonly SemaphoreSlim _evaluationSemaphore = new(1, 1);

    // Set for each pass over the rooms: in relay mode, while the boiler is off, radiator valves are not moved at all,
    // neither opened nor shut. With no hot water behind them their position makes no difference, and every move spends
    // the TRV's battery (owner, 2026-10-19). The boiler is decided before the rooms, so they are brought into line in the
    // same pass that turns it on. In boiler-thermostat mode the app cannot know when the boiler runs, so valves follow
    // their rooms.
    private bool _valvesWaitForBoiler = false;

    // The valves commanded this pass and whether each was sent open. HA reports a command only a moment after it is
    // sent, so reading a valve back in the same pass still shows where it was (see IsValveOpenAfterPass).
    private readonly Dictionary<string, bool> _valvesCommandedThisPass = new(StringComparer.OrdinalIgnoreCase);

    // Valve rooms calling for heat from the boiler. A room starts calling once it is HysteresisOffset below its
    // target (where its valve would open) and stops once it is HysteresisOffset above it (where its valve would shut,
    // owner, 2026-11-14); the boiler goes off when none is calling. So a room a fraction short that never started
    // calling cannot hold the boiler on with every valve shut, and a small room that a short run warms past its target
    // is not started again within the hour (it was, 5-7 times a night, as Bedroom 3 was seen to on 2026-11-10 to 13).
    private readonly HashSet<int> _roomsCallingForHeat = [];

    // Whether each device (by entity ID) wants heat, for its hysteresis. Kept per device rather than read from the
    // device, because a device can want heat while its rules hold it off, and pre-heat differs between devices.
    // Not saved: after a restart each device starts from what it is doing.
    private readonly Dictionary<string, bool> _devicesWantingHeat = new(StringComparer.OrdinalIgnoreCase);

    // Refreshed at the start of every evaluation pass (PrepareDeviceRulesAsync): the per-device rules in
    // force, whether they are the built-in defaults, and which presence sources are in use right now.
    private Dictionary<string, DeviceRulesDto>? _deviceRules;
    private bool _deviceRulesAreDefault = true;
    private Dictionary<string, bool> _presenceInUse = new(StringComparer.OrdinalIgnoreCase);
    private PresenceSnapshot? _presence;

    // Devices that want heat but whose rules hold them off, by entity ID, published as HeldOffByRules (owner, 2026-11-01).
    private readonly HashSet<string> _devicesHeldOffByRules = new(StringComparer.OrdinalIgnoreCase);

    // The house's replaceable batteries, sent with every room-state upload for the UI's low-battery icons (owner,
    // 2026-10-20). Optional so tests need not supply it. A battery changing is a reason to upload on its own.
    private readonly IBatteryOverview? _batteryOverview;
    private string? _uploadedBatteries;

    // Whether the relay was available (null: not in relay mode) in the last boiler state uploaded, so the website's status
    // page hears of an outage that began between passes (comparing the boiler before and after one pass cannot see that).
    private bool? _uploadedRelayAvailable;

    // How fast each radiator valve has warmed its room (owner, 2026-10-20), which an Auto pre-heat is worked out from.
    // Optional so tests need not supply it; without it every Auto valve uses the 30-minute fallback.
    private readonly IWarmUpRates? _warmUpRates;

    // Watches every radiator valve for letting water through while shut or staying cold while open (owner,
    // 2026-10-23). Optional so tests need not supply it.
    private readonly IValveHealthMonitor? _valveHealth;

    // When each room thermometer last reported (owner, 2026-10-31). Optional so tests need not supply it; without it no
    // thermometer is ever taken as silent.
    private readonly IThermometerReports? _thermometerReports;

    // A thermometer that has not reported for this long has stopped, and its zone's temperature is unknown (HOME-ASSISTANT.md
    // gotcha 32: Ste's desk thermometer went silent at 12:57 on 2026-10-31 and the app heated on its last reading for over
    // three hours). Working ones can go 8 hours with no change of value, and HA's last_reported can sit for hours too, so
    // what is measured is when ZHA last heard from the device at all (ThermometerReports). Sampled for an hour on
    // 2026-10-31, every room thermometer was heard from at least every 32 minutes (most within 15), so 90 leaves room.
    internal static readonly TimeSpan ThermometerSilentAfter = TimeSpan.FromMinutes(90);

    // Thermometers that have gone silent, by entity ID, with when each last reported. Refreshed at the start of every pass.
    private readonly Dictionary<string, DateTimeOffset> _silentThermometers = new(StringComparer.OrdinalIgnoreCase);

    // The warmer track an Auto valve has begun pre-heating for, by entity ID, so that the pre-heat, once started, is
    // kept until the track begins. Without it the time needed would shrink as the room warmed, and a valve whose rate
    // was a little pessimistic would shut again part-way and start over.
    private readonly Dictionary<string, int> _autoPreHeatTrackIds = new(StringComparer.OrdinalIgnoreCase);

    // Devices that have started pre-heating for a "ready by" boost, mapped to which boost (its start and ready-by
    // instants), so a device carries on until the boost holds, as with _autoPreHeatTrackIds, and a boost set again
    // starts afresh.
    private readonly Dictionary<string, string> _boostPreHeatStarted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The longest a "ready by" boost will start ahead: a cold room can need hours, more than a schedule's pre-heat.</summary>
    private static readonly TimeSpan LongestBoostPreHeat = TimeSpan.FromHours(6);

    public HeatingControlService(
        IHaContext ha,
        INamedEntities namedEntities,
        IScheduler scheduler,
        ILogger<HeatingControlService> logger,
        IHomeBattery homeBattery,
        IElectricityMeter electricityMeter,
        IPresenceService presenceService,
        TimeProvider timeProvider,
        ISchedulePersistenceService schedulePersistence,
        IRoomStatePersistenceService statePersistence,
        IDeviceSettingsPersistenceService deviceSettings,
        IBatteryOverview? batteryOverview = null,
        IWarmUpRates? warmUpRates = null,
        IValveHealthMonitor? valveHealth = null,
        IThermometerReports? thermometerReports = null,
        Notifications.IHeatingFacts? heatingFacts = null)
    {
        _batteryOverview = batteryOverview;
        _warmUpRates = warmUpRates;
        _valveHealth = valveHealth;
        _thermometerReports = thermometerReports;
        _heatingFacts = heatingFacts;
        _ha = ha;
        _namedEntities = namedEntities;
        _scheduler = scheduler;
        _logger = logger;
        _homeBattery = homeBattery;
        _electricityMeter = electricityMeter;
        _presenceService = presenceService;
        _timeProvider = timeProvider;
        _schedulePersistence = schedulePersistence;
        _statePersistence = statePersistence;
        _deviceSettings = deviceSettings;

        EntityExistenceValidator.ValidateEntities(ha, logger,
            namedEntities.GamesRoomHeaterSmartPlugOnOff.EntityId,
            namedEntities.DiningRoomHeaterSmartPlugOnOff.EntityId,
            namedEntities.Bedroom1HeaterSmartPlugOnOff.EntityId,
            namedEntities.KitchenHeaterSmartPlugOnOff.EntityId,
            namedEntities.GamesRoomDeskPlugOnOff.EntityId,
            namedEntities.GamesRoomDeskPlugPower.EntityId,
            namedEntities.DiningRoomDeskPlugOnOff.EntityId,
            namedEntities.DiningRoomDeskPlugPower.EntityId,
            namedEntities.GamesRoomDeskTemperature.EntityId,
            namedEntities.KitchenTemperature.EntityId,
            namedEntities.Bedroom1Temperature.EntityId,
            namedEntities.Bedroom2Temperature.EntityId,
            namedEntities.Bedroom3Temperature.EntityId,
            namedEntities.UpstairsBathroomTemperature.EntityId,
            namedEntities.DiningRoomClimateTemperature.EntityId,
            namedEntities.LivingRoomClimateTemperature.EntityId,
            namedEntities.DenClimateTemperature.EntityId,
            namedEntities.HallwayClimateTemperature.EntityId,
            namedEntities.DiningRoomRadiatorThermostat.EntityId,
            namedEntities.LivingRoomRadiatorThermostat.EntityId,
            namedEntities.Bedroom1RadiatorThermostat.EntityId,
            namedEntities.Bedroom2RadiatorThermostat.EntityId,
            namedEntities.Bedroom3RadiatorThermostat.EntityId,
            namedEntities.DenRadiator1Thermostat.EntityId,
            namedEntities.DenRadiator2Thermostat.EntityId,
            namedEntities.BoilerRelay.EntityId);
    }

    public void Start()
    {
        // Subscribe to schedule updates from SignalR
        _schedulePersistence.SchedulesUpdated += async () =>
        {
            await EvaluateAllSchedules("SignalR schedules updated notification");
        };

        // Pick up a boiler control path change as soon as the UI saves one, rather than waiting
        // for the next periodic recheck. Delivered over the existing "device-settings-changed"
        // SignalR path.
        _deviceSettings.SettingsUpdated += async () =>
        {
            await EvaluateAllSchedules("device settings updated notification");
        };

        // Start the schedule persistence service (loads from local storage and connects to SignalR)
        Task.Run(async () =>
        {
            await _schedulePersistence.StartAsync();

            // Initial evaluation
            await EvaluateAllSchedules("app startup");
        });

        ScheduleValveExercise();

        // The thermometers' frost icons are set the moment each thermometer reports, when it listens (owner, 2026-12-03).
        SubscribeToThermometerReports();

        // Schedule periodic evaluation of all schedules
        _scheduler.SchedulePeriodic(TimeSpan.FromMinutes(_recheckEveryXMinutes), async () => await EvaluateAllSchedules($"{_recheckEveryXMinutes} minute period recheck"));

        // Subscribe to temperature changes
        _namedEntities.GamesRoomDeskTemperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("games room temperature changed"));
        _namedEntities.GamesRoomDeskPlugOnOff.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("games room desk plug state changed"));
        _namedEntities.KitchenTemperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("kitchen temperature changed"));
        _namedEntities.Bedroom1Temperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("bedroom 1 temperature changed"));
        // These two used to be left to the 5-minute recheck; a warm-up is timed from the readings, so they count too.
        _namedEntities.Bedroom2Temperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("bedroom 2 temperature changed"));
        _namedEntities.Bedroom3Temperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("bedroom 3 temperature changed"));
        _namedEntities.DiningRoomDeskPlugOnOff.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("dining room desk plug state changed"));
        _namedEntities.DiningRoomClimateTemperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("dining room temperature changed"));
        _namedEntities.LivingRoomClimateTemperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("living room temperature changed"));
        _namedEntities.DenClimateTemperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("den temperature changed"));
        _namedEntities.HallwayClimateTemperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("hallway temperature changed"));
        _namedEntities.UpstairsBathroomTemperature.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("upstairs bathroom temperature changed"));

        // Room presence from TVs and lights (PresenceService). A TV is normally switched with its
        // remote, not its plug, so its power draw is what changes.
        // The den TV latches on at one threshold and off at another, so a re-evaluation follows either crossing.
        ReevaluateWhenPowerCrosses(_namedEntities.DenTvPlugPower, PresenceService.DenTvInUseWatts, "den TV");
        ReevaluateWhenPowerCrosses(_namedEntities.DenTvPlugPower, PresenceService.DenTvOffWatts, "den TV (30 W)");
        ReevaluateWhenPowerCrosses(_namedEntities.LivingRoomTvPlugPower, PresenceService.LivingRoomTvInUseWatts, "living room TV");
        // Ruth's desk stays in use for a while after its draw drops, so a drop is re-checked once that hold is over.
        ReevaluateWhenPowerCrosses(_namedEntities.DiningRoomDeskPlugPower, PresenceService.DiningDeskInUseWatts, "Ruth's desk",
            PresenceService.DiningDeskHold + TimeSpan.FromSeconds(1));
        _namedEntities.LivingRoomStickLightsPlugOnOff.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("living room stick lights switched"));

        // Subscribe to power changes
        _homeBattery.OnBatteryChargePercentChanged(async _ => await EvaluateAllSchedules("home battery charge changed"));
        _electricityMeter.OnCurrentRatePerKwhChanged(async _ => await EvaluateAllSchedules("electricity import rate changed"));

        // The relay switched by anything else (the HA UI, a power cut) is put back at once, not at the next periodic check.
        // The app's own commands come back here too, and change nothing.
        _namedEntities.BoilerRelay.SubscribeToStateChangesAsync(async change => await EvaluateAllSchedules("boiler relay changed"));
    }

    /// <summary>
    /// Re-evaluates schedules shortly after a power reading crosses a presence threshold, in either
    /// direction, rather than on every reading: plugs report every few seconds. The delay lets a "must
    /// have drawn this for N seconds" rule (the living room TV) see the crossing as settled; for a
    /// look-back rule (the den) it is merely harmless. A detector with a hold after the draw drops (Ruth's desk)
    /// passes <paramref name="afterDrop"/>, so the drop is re-checked once the hold is over rather than at the next
    /// periodic recheck.
    /// </summary>
    private void ReevaluateWhenPowerCrosses(ICustomNumericSensorEntity power, double thresholdWatts, string what, TimeSpan? afterDrop = null)
    {
        bool wasDrawing = false;
        power.SubscribeToStateChangesAsync(reading =>
        {
            bool drawing = reading.State >= thresholdWatts;
            if (drawing != wasDrawing)
            {
                wasDrawing = drawing;
                string trigger = drawing ? $"{what} turned on" : $"{what} turned off";
                TimeSpan delay = drawing ? PresencePowerSettleDelay : afterDrop ?? PresencePowerSettleDelay;
                _scheduler.Schedule(delay, async () => await EvaluateAllSchedules(trigger));
            }

            return Task.CompletedTask;
        });
    }

    private async Task<RoomSchedules> LoadSchedulesAsync()
    {
        RoomSchedules? schedules = await _schedulePersistence.GetSchedulesAsync();

        // If we have schedules, set them up
        if (schedules != null && schedules.Rooms.Count > 0)
        {
            // Set up delegates for each schedule
            foreach (RoomSchedule schedule in schedules.Rooms)
            {
                schedule.GetCurrentTemperature = () => Task.FromResult(GetCurrentTemperatureForRoom(schedule));
            }

            _logger.LogDebug("Loaded {Count} schedules", schedules.Rooms.Count);

            // Initialize room states for any new rooms
            foreach (RoomSchedule schedule in schedules.Rooms)
            {
                if (!_roomStates.ContainsKey(schedule.Id))
                {
                    _roomStates[schedule.Id] = new RoomState
                    {
                        RoomId = schedule.Id,
                        CurrentTemperature = GetCurrentTemperatureForRoom(schedule),
                        HeatingActive = false,
                        ActiveScheduleTrackId = 0,
                        LastUpdated = DateTimeOffset.UtcNow,
                        Capabilities = GetRoomCapabilities(schedule),
                        Devices = GetDevicesForRoom(schedule),
                        Occupancy = DescribeOccupancy(schedule)
                    };
                }
            }

            if (!_hasUploadedState)
            {
                await UpdateRoomStatesAsync();
                _hasUploadedState = true;
            }
        }

        return schedules ?? new();
    }

    private async Task UpdateRoomStatesAsync()
    {
        try
        {
            RoomSchedules schedules = await _schedulePersistence.GetSchedulesAsync();
            if (schedules != null)
            {
                foreach (KeyValuePair<int, RoomState> kvp in _roomStates)
                {
                    RoomSchedule? schedule = schedules.Rooms.Find(r => r.Id == kvp.Value.RoomId);
                    if (schedule == null)
                    {
                        continue;
                    }

                    kvp.Value.Capabilities = GetRoomCapabilities(schedule);
                    kvp.Value.Devices = GetDevicesForRoom(schedule);
                    kvp.Value.Occupancy = DescribeOccupancy(schedule);
                    kvp.Value.CurrentTemperature = GetCurrentTemperatureForRoom(schedule);
                }
            }

            // Upload to API (SignalR notification will be broadcast automatically)
            List<BatteryDeviceDto>? batteries = ReadBatteries();
            BoilerStateDto boilerToUpload = DescribeBoiler();
            await _statePersistence.SetStatesAsync(_roomStates, boilerToUpload, batteries);
            _uploadedRelayAvailable = boilerToUpload.RelayAvailable;
            _uploadedBatteries = DescribeBatteries(batteries);
            PublishHeatingFacts(schedules);
            _logger.LogDebug("Updated room states");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating room states");
        }
    }

    public async Task EvaluateAllSchedules(string trigger)
    {
        try
        {
            await _evaluationSemaphore.WaitAsync();
            if (_valveExerciseRunning)
            {
                // The monthly valve exercise owns the valves and the boiler while it runs; it evaluates when done.
                _logger.LogDebug("Evaluation skipped during the valve exercise. Triggered by {Trigger}", trigger);
                return;
            }

            await PrepareDeviceRulesAsync();
            RoomSchedules schedules = await LoadSchedulesAsync();
            // Before anything reads a temperature: a thermometer gone silent makes its zones' temperature unknown.
            bool thermometersChanged = await RefreshSilentThermometersAsync(schedules);

            // 1. The boiler's mode, and on entering relay mode, what the relay is doing.
            BoilerStateDto boilerBefore = DescribeBoiler();
            BoilerControlPath controlPath = await UpdateBoilerControlPathAsync(trigger);
            bool relayMode = controlPath == BoilerControlPath.Relay;

            // 2. What every room wants, before anything moves.
            Dictionary<int, RoomTarget> targets = [];
            foreach (RoomSchedule schedule in schedules.Rooms)
            {
                RoomTarget? target = await ResolveTargetAsync(schedules.HouseOccupancyState, schedule);
                if (target != null)
                {
                    targets[schedule.Id] = target;
                }
            }

            // 3. The boiler, decided and its relay switched before any valve moves, so that valves are only moved when
            //    there will be hot water behind them. The relay is checked on every pass, whether or not the decision
            //    changed (owner, 2026-10-31).
            _boilerWasOnAtStartOfPass = _boilerOn;
            _valvesCommandedThisPass.Clear();
            if (relayMode)
            {
                DecideBoiler(schedules, targets, trigger);
                await EnsureBoilerRelayAsync(trigger);
            }

            // 4. The rooms' devices.
            _valvesWaitForBoiler = relayMode && !_boilerOn;
            bool hasStateChanged = thermometersChanged;
            foreach (RoomSchedule schedule in schedules.Rooms)
            {
                if (targets.TryGetValue(schedule.Id, out RoomTarget? target))
                {
                    hasStateChanged |= await EvaluateSchedule(schedule, target, trigger);
                }
                else if (GetCurrentTemperatureForRoom(schedule) == null && GetSwitchesForRoom(schedule).Length > 0)
                {
                    hasStateChanged |= await StopHeatingWithoutAReadingAsync(schedule, trigger);
                }
            }

            // The thermometers' frost icons show "below target" (owner, 2026-12-03).
            UpdateThermometerFrostSettings(schedules, targets);

            // Which tracks are due but held back by their room-occupancy condition, for the UI to explain on the track.
            foreach (RoomSchedule schedule in schedules.Rooms)
            {
                if (_roomStates.TryGetValue(schedule.Id, out RoomState? waitingState))
                {
                    List<int> waiting = await FindTracksWaitingForOccupancyAsync(schedules.HouseOccupancyState, schedule);
                    if (!waiting.SequenceEqual(waitingState.WaitingForOccupancyTrackIds))
                    {
                        waitingState.WaitingForOccupancyTrackIds = waiting;
                        hasStateChanged = true;
                    }
                }
            }

            // A room with nothing to switch (the upstairs bathroom) is never evaluated above, so its reading would only
            // reach the UI when something else happened to upload. A changed reading is worth an upload on its own.
            foreach (RoomSchedule schedule in schedules.Rooms)
            {
                if (_roomStates.TryGetValue(schedule.Id, out RoomState? shown) && shown.CurrentTemperature != GetCurrentTemperatureForRoom(schedule))
                {
                    hasStateChanged = true;
                }
            }

            // 5. What the valves did this pass, for the valve-health monitor, which needs to know when the boiler ran.
            if (relayMode)
            {
                ObserveValveHealth(schedules);
            }

            // The UI shows the boiler too, so a change of mode or of the boiler is worth an upload on its own.
            BoilerStateDto boilerAfter = DescribeBoiler();
            hasStateChanged |= boilerAfter.AppControlsBoiler != boilerBefore.AppControlsBoiler
                || boilerAfter.BelievedOn != boilerBefore.BelievedOn
                || boilerAfter.Since != boilerBefore.Since
                || boilerAfter.RelayAvailable != _uploadedRelayAvailable;

            // So does a battery level, area or name changing (checked every pass; levels move slowly).
            hasStateChanged |= _batteryOverview != null && DescribeBatteries(ReadBatteries()) != _uploadedBatteries;

            if (hasStateChanged)
            {
                await UpdateRoomStatesAsync();
            }
        }
        catch (Exception ex)
        {
            // Evaluations run from timers and event handlers, where an exception would vanish without trace.
            _logger.LogError(ex, "Heating evaluation failed. Triggered by {Trigger}", trigger);
        }
        finally
        {
            _evaluationSemaphore.Release();
        }
    }

    /// <summary>
    /// What a room wants this pass, with the thermometer reading it is judged against. The base is what it wants now
    /// (a boost, or its active track). Each device may start early for a warmer track later today, by its own
    /// pre-heat (<see cref="DeviceRulesDto.PreHeatMinutes"/>), so devices in one room can aim at different
    /// temperatures at the same moment: a radiator 30 minutes ahead, a fan heater 10.
    /// </summary>
    private sealed record RoomTarget(
        double CurrentTemperature,
        DeviceTarget Base,
        IReadOnlyList<(TimeSpan StartsAt, HeatingScheduleTrack Track)> UpcomingWarmer,
        TimeSpan Now,
        string? HeatStopsSoon,
        PendingBoost? PendingBoost = null)
    {
        /// <summary>The target for a device that pre-heats this many minutes ahead.</summary>
        public DeviceTarget For(int preHeatMinutes)
        {
            foreach ((TimeSpan startsAt, HeatingScheduleTrack track) in UpcomingWarmer)
            {
                if (Now >= startsAt - TimeSpan.FromMinutes(preHeatMinutes))
                {
                    return new DeviceTarget(track.Temperature, track, "pre-heating for upcoming schedule");
                }
            }

            return Base;
        }
    }

    private sealed record DeviceTarget(double Temperature, HeatingScheduleTrack? Track, string Reason, bool IsBoostPreHeat = false);

    /// <summary>A "ready by" boost that has not reached its ready-by time yet: the room follows its schedule until a device must start for it.</summary>
    private sealed record PendingBoost(double Temperature, DateTimeOffset ReadyBy, string Token);

    private static string? EntityIdOf(object device) => device switch
    {
        ICustomSwitchEntity plug => plug.EntityId,
        ICustomClimateControlEntity valve => valve.EntityId,
        _ => null
    };

    /// <summary>This device's target: the room's, brought forward by the device's own pre-heat.</summary>
    private DeviceTarget TargetFor(RoomSchedule room, RoomTarget target, object device)
    {
        DeviceTarget scheduled = ScheduledTargetFor(room, target, device);
        return target.PendingBoost is { } pending ? BoostPreHeatTarget(room, target, device, pending, scheduled) : scheduled;
    }

    /// <summary>
    /// Where a device with a "ready by" boost ahead aims: the boost's temperature once it must start to get the room there
    /// by <see cref="PendingBoost.ReadyBy"/>, else whatever the schedule has it aim at (<paramref name="scheduled"/>).
    /// The lead is how long the room needs to rise from where it is now, at this device's measured warm-up rate (a valve
    /// without one borrows its zone's slowest, see <see cref="WarmUpRateSourceFor"/>), whatever the device's pre-heat
    /// setting for schedules says: the point is to arrive on time, not to start a fixed time early. Without any measured
    /// rate it uses its configured pre-heat (30 minutes for a radiator). Once started it carries on until the boost holds,
    /// so a rate a little pessimistic does not stop it as the room warms.
    /// </summary>
    private DeviceTarget BoostPreHeatTarget(RoomSchedule room, RoomTarget target, object device, PendingBoost pending, DeviceTarget scheduled)
    {
        // Nothing to warm: the boost is judged when it holds, and never pre-cools.
        double rise = pending.Temperature - target.CurrentTemperature;
        if (pending.Temperature <= scheduled.Temperature)
        {
            return scheduled;
        }

        string? entityId = EntityIdOf(device);
        string key = entityId ?? $"towel-rail-{room.Id}";
        bool isValve = device is ICustomClimateControlEntity or TowelRail;

        if (!_boostPreHeatStarted.TryGetValue(key, out string? startedFor) || startedFor != pending.Token)
        {
            TimeSpan lead;
            if (rise <= 0)
            {
                lead = TimeSpan.Zero;
            }
            else if (entityId != null
                && WarmUpRateSourceFor(room, entityId, device is ICustomClimateControlEntity) is string rateSource
                && _warmUpRates?.MinutesToRise(rateSource, rise) is int minutes)
            {
                lead = TimeSpan.FromMinutes(minutes);
            }
            else
            {
                lead = TimeSpan.FromMinutes(DeviceRulesDto.PreHeatFor(entityId == null ? null : GetRulesFor(entityId), isValve));
            }

            if (_timeProvider.GetUtcNow() < pending.ReadyBy - (lead < LongestBoostPreHeat ? lead : LongestBoostPreHeat))
            {
                return scheduled;
            }

            _boostPreHeatStarted[key] = pending.Token;
            _logger.LogInformation(
                "Room {Room}: {Device} starts for the boost to {Temperature}°C that is due by {ReadyBy:HH:mm} ({Lead:0} minutes ahead, room at {Current}°C)",
                room.Name, key, pending.Temperature, pending.ReadyBy.ToLocalTime(), lead.TotalMinutes, target.CurrentTemperature);
        }

        return new DeviceTarget(pending.Temperature, null, "pre-heating for boost", IsBoostPreHeat: true);
    }

    private DeviceTarget ScheduledTargetFor(RoomSchedule room, RoomTarget target, object device)
    {
        string? entityId = EntityIdOf(device);
        DeviceRulesDto? rules = entityId == null ? null : GetRulesFor(entityId);
        // A towel rail is a radiator too, warming its room as slowly, so it takes a radiator's default pre-heat.
        bool isValve = device is ICustomClimateControlEntity or TowelRail;

        if (entityId != null && DeviceRulesDto.IsAutoPreHeat(rules, isValve)
            && WarmUpRateSourceFor(room, entityId, device is ICustomClimateControlEntity) is string rateSource)
        {
            return AutoPreHeatTarget(target, entityId, rateSource);
        }

        // A fixed pre-heat, or an Auto device with no measured rate in reach (which then uses the 30-minute fallback).
        return target.For(DeviceRulesDto.PreHeatFor(rules, isValve));
    }

    /// <summary>
    /// Whose warm-up rate an Auto device goes by: its own once it has one. A radiator valve with none yet borrows the
    /// slowest measured valve's in the same zone (owner, 2026-10-23), since the radiators in a zone warm one room
    /// together. Without that a second valve could never be measured: on the 30-minute fallback it opened after the
    /// measured one had nearly warmed the room, which then reached the target before a warm-up counts (den radiator 2,
    /// 2026-10-23). Opening alongside the other, its runs are long enough to give it samples of its own. The slowest,
    /// because starting a little early is the safer mistake. Heater plugs never borrow, nor lend: a fan heater warms a
    /// room many times faster than a radiator. Null when there is no rate to go by.
    /// </summary>
    private string? WarmUpRateSourceFor(RoomSchedule room, string entityId, bool isRadiatorValve)
    {
        if (_warmUpRates == null)
        {
            return null;
        }

        if (_warmUpRates.RateFor(entityId) != null)
        {
            return entityId;
        }

        if (!isRadiatorValve)
        {
            return null;
        }

        return GetSwitchesForRoom(room)
            .OfType<ICustomClimateControlEntity>()
            .Where(valve => !string.Equals(valve.EntityId, entityId, StringComparison.OrdinalIgnoreCase))
            .Select(valve => (valve.EntityId, Rate: _warmUpRates.RateFor(valve.EntityId)))
            .Where(candidate => candidate.Rate != null)
            .OrderBy(candidate => candidate.Rate)
            .Select(candidate => candidate.EntityId)
            .FirstOrDefault();
    }

    /// <summary>
    /// An Auto device's target: it starts for a warmer track once the time its warm-up rate (that of
    /// <paramref name="rateSource"/>, see <see cref="WarmUpRateSourceFor"/>) says the room needs, from the temperature it
    /// is at now, reaches back to now (never more than <see cref="DeviceRulesDto.MaxAutoPreHeatMinutes"/>). Once started it
    /// carries on until the track begins.
    /// </summary>
    private DeviceTarget AutoPreHeatTarget(RoomTarget target, string entityId, string rateSource)
    {
        if (_autoPreHeatTrackIds.TryGetValue(entityId, out int startedTrackId))
        {
            foreach ((TimeSpan startsAt, HeatingScheduleTrack track) in target.UpcomingWarmer)
            {
                if (track.Id == startedTrackId && target.Now < startsAt)
                {
                    return new DeviceTarget(track.Temperature, track, "pre-heating for upcoming schedule");
                }
            }

            // The track has begun, or no longer applies.
            _autoPreHeatTrackIds.Remove(entityId);
        }

        foreach ((TimeSpan startsAt, HeatingScheduleTrack track) in target.UpcomingWarmer)
        {
            int minutes = Math.Min(
                _warmUpRates?.MinutesToRise(rateSource, track.Temperature - target.CurrentTemperature) ?? DeviceRulesDto.DefaultValvePreHeatMinutes,
                DeviceRulesDto.MaxAutoPreHeatMinutes);

            if (target.Now >= startsAt - TimeSpan.FromMinutes(minutes))
            {
                _autoPreHeatTrackIds[entityId] = track.Id;
                return new DeviceTarget(track.Temperature, track, "pre-heating for upcoming schedule");
            }
        }

        return target.Base;
    }

    /// <summary>
    /// Whether a boost (the owner's, a group boost or a guest's QR override) is running now. Compares
    /// instants, not clock faces: the end is a DateTimeOffset (the UI sends it in UTC), and comparing its
    /// .DateTime to the local wall clock ended every boost an hour early in British Summer Time.
    /// </summary>
    private bool IsBoostRunning(RoomSchedule room)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        return room.Boost is { EndTime: DateTimeOffset boostEnd, Temperature: not null }
            && boostEnd > now
            && (room.Boost.ReadyBy is not DateTimeOffset readyBy || readyBy <= now);
    }

    /// <summary>
    /// The room's boost if it has a ready-by time that is still ahead (and the boost has not ended), else null. Until
    /// that time the room follows its schedule, and each device starts early enough to be there by it
    /// (<see cref="BoostPreHeatTarget"/>); from it the boost is running (<see cref="IsBoostRunning"/>).
    /// </summary>
    private PendingBoost? FindPendingBoost(RoomSchedule room)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        return room.Boost is { EndTime: DateTimeOffset boostEnd, Temperature: double temperature, ReadyBy: DateTimeOffset readyBy }
            && readyBy > now && boostEnd > now
            ? new PendingBoost(temperature, readyBy, $"{room.Boost.StartTime:O}|{readyBy:O}")
            : null;
    }

    /// <summary>
    /// What the room should be at right now (a boost, the active track, or a pre-heat track) and its
    /// current temperature. Null when there is no reading, nothing to control, or no track applies.
    /// </summary>
    private async Task<RoomTarget?> ResolveTargetAsync(HouseOccupancyState houseOccupancyState, RoomSchedule roomHeatingSchedule)
    {
        DateTime now = _timeProvider.GetLocalNow().DateTime;
        TimeOnly currentTime = TimeOnly.FromDateTime(now);

        Days currentDay = now.DayOfWeek switch
        {
            DayOfWeek.Monday => Days.Monday,
            DayOfWeek.Tuesday => Days.Tuesday,
            DayOfWeek.Wednesday => Days.Wednesday,
            DayOfWeek.Thursday => Days.Thursday,
            DayOfWeek.Friday => Days.Friday,
            DayOfWeek.Saturday => Days.Saturday,
            DayOfWeek.Sunday => Days.Sunday,
            _ => Days.Everyday
        };

        // Get the current temperature, either from the supplied delegate, or the service's own function.
        double? currentTemperature = roomHeatingSchedule.GetCurrentTemperature != null ? await roomHeatingSchedule.GetCurrentTemperature() : GetCurrentTemperatureForRoom(roomHeatingSchedule);
        if (currentTemperature == null)
        {
            return null;
        }

        // A room with nothing to switch is not evaluated at all.
        if (GetSwitchesForRoom(roomHeatingSchedule).Length == 0)
        {
            return null;
        }

        // A boost — the owner's, a group boost, or a guest's QR override — sets the exact temperature, up or
        // down, until it ends (owner, 2026-10-19), with no pre-heat. Per-device rules still decide whether each
        // device may run.
        if (IsBoostRunning(roomHeatingSchedule))
        {
            return new RoomTarget(currentTemperature.Value,
                new DeviceTarget(roomHeatingSchedule.Boost?.Temperature ?? 0, null, "boost is active"),
                [], now.TimeOfDay,
                await WhyHeatStopsSoonAsync(houseOccupancyState, roomHeatingSchedule, now, currentTemperature.Value));
        }

        // What it should be RIGHT NOW: the latest track that has started.
        HeatingScheduleTrack? currentActiveTrack = await FindCurrentActiveSchedule(houseOccupancyState, roomHeatingSchedule, now, currentDay);
        if (currentActiveTrack == null)
        {
            return null;
        }

        // And the warmer tracks still to come today, which a device may pre-heat for (never pre-cool).
        List<(TimeSpan StartsAt, HeatingScheduleTrack Track)> upcoming =
            await FindUpcomingWarmerTracks(houseOccupancyState, roomHeatingSchedule, now, currentDay, currentActiveTrack.Temperature);

        return new RoomTarget(currentTemperature.Value,
            new DeviceTarget(currentActiveTrack.Temperature, currentActiveTrack, "current active schedule"),
            upcoming, now.TimeOfDay,
            await WhyHeatStopsSoonAsync(houseOccupancyState, roomHeatingSchedule, now, currentTemperature.Value),
            FindPendingBoost(roomHeatingSchedule));
    }

    /// <summary>
    /// Why the room will have no use for heat by <see cref="BoilerStartLookAhead"/> from now, so it should not help start
    /// the boiler; null if it still will. It looks at the track that will be active then, at the room's temperature now.
    /// A boost replaces the schedule until it ends, so a running boost only looks at the schedule once it ends within
    /// that time. Found 2026-11-03, when Bedroom 3 started the boiler at 22:58:59 for a 19 °C target that fell to 18 °C at
    /// 23:00, with the room at 18.7 °C: a run of 61 seconds.
    /// </summary>
    private async Task<string?> WhyHeatStopsSoonAsync(HouseOccupancyState houseOccupancyState, RoomSchedule room, DateTime now, double currentTemperature)
    {
        bool boostRunning = IsBoostRunning(room);
        if (boostRunning && room.Boost!.EndTime > _timeProvider.GetUtcNow() + BoilerStartLookAhead)
        {
            return null;
        }

        DateTime soon = now + BoilerStartLookAhead;
        HeatingScheduleTrack? track = await FindCurrentActiveSchedule(houseOccupancyState, room, soon, ToDays(soon.DayOfWeek));
        string change = boostRunning ? "its boost is about to end" : "its schedule is about to change";
        if (track == null)
        {
            return $"{change}, and no schedule applies after that";
        }

        return currentTemperature >= track.Temperature
            ? $"{change} to {track.Temperature}°C, and it is already at {currentTemperature}°C"
            : null;
    }

    /// <summary>
    /// Decides each of the room's devices on its own: whether it wants heat against its own target (its pre-heat
    /// may have started while another device's has not), with the hysteresis remembered per device, and whether
    /// its rules let it run. A device whose rules stop passing is switched off even if it still wants heat, and back
    /// on when they pass again. A valve waiting for the boiler is not moved at all (see _valvesWaitForBoiler). Each
    /// device gets at most one command per pass. Records the room's state for the UI; returns whether it changed.
    /// </summary>
    private async Task<bool> EvaluateSchedule(RoomSchedule roomHeatingSchedule, RoomTarget target, string trigger)
    {
        double currentTemperature = target.CurrentTemperature;
        DeviceTarget roomTarget = target.Base;
        bool anyHeating = false;

        // Which kind of heat it is, for the history: radiator valves and the towel rail take theirs from the boiler,
        // a heater plug is electric and needs no boiler (owner, 2026-11-03). A zone with Bedroom 1's two can have both.
        bool heatingFromBoiler = false;
        bool heatingFromElectric = false;

        foreach (object device in GetSwitchesForRoom(roomHeatingSchedule))
        {
            if (device is TowelRail)
            {
                // Nothing to switch: the boiler was already decided for it (DecideBoiler). It sets the room's target
                // all the same, and is heating whenever the app has the boiler on.
                DeviceTarget railTarget = TargetFor(roomHeatingSchedule, target, device);
                if (railTarget.Temperature > roomTarget.Temperature)
                {
                    roomTarget = railTarget;
                }

                bool railHot = IsTowelRailHot();
                anyHeating |= railHot;
                heatingFromBoiler |= railHot;
                continue;
            }

            string? entityId = EntityIdOf(device);
            Func<bool, Task<bool>>? toggle = GetOnToggleFuncForSingleDevice(device);
            if (entityId == null || toggle == null)
            {
                continue;
            }

            DeviceTarget deviceTarget = TargetFor(roomHeatingSchedule, target, device);
            if (deviceTarget.Temperature > roomTarget.Temperature)
            {
                roomTarget = deviceTarget;
            }

            // Hysteresis: once wanting heat, carry on until HysteresisOffset above the target; once not, wait until
            // HysteresisOffset below it. Remembered per device, starting from what the device is doing now.
            bool isOn = IsDeviceOn(device);
            bool wanting = _devicesWantingHeat.TryGetValue(entityId, out bool remembered) ? remembered : isOn;
            if (wanting && currentTemperature >= deviceTarget.Temperature + HysteresisOffset)
            {
                wanting = false;
            }
            else if (!wanting && currentTemperature <= deviceTarget.Temperature - HysteresisOffset)
            {
                wanting = true;
            }

            _devicesWantingHeat[entityId] = wanting;
            bool allowed = IsDeviceAllowed(device);
            SetHeldOffByRules(entityId, wanting && !allowed);

            if (IsWaitingForBoiler(device))
            {
                // With the boiler off a valve's position makes no difference, so it is neither opened nor shut,
                // and it is not heating the room whatever its setpoint says. The exception is the pass in which the
                // boiler was just turned off: the valve is still open from before, and the reading that finished its
                // warm-up arrived in this pass.
                _warmUpRates?.Observe(
                    entityId,
                    (_boilerOn || _boilerWasOnAtStartOfPass) && wanting && allowed,
                    currentTemperature, deviceTarget.Temperature, _timeProvider.GetUtcNow());
                continue;
            }

            bool desiredOn = wanting && allowed;

            // A valve counts as warming its room while it is meant to be open and the boiler is on. The
            // intended state rather than the one read back: HA reports a command a moment after it is sent.
            // A heater plug needs no boiler: it is warming its room whenever it is meant to be on (owner, 2026-10-21).
            if (device is ICustomClimateControlEntity)
            {
                _warmUpRates?.Observe(entityId, (_boilerOn || _boilerWasOnAtStartOfPass) && desiredOn, currentTemperature, deviceTarget.Temperature, _timeProvider.GetUtcNow());
            }
            else if (device is ICustomSwitchEntity)
            {
                _warmUpRates?.Observe(entityId, desiredOn, currentTemperature, deviceTarget.Temperature, _timeProvider.GetUtcNow(), WarmUpRates.HeaterMinimumMinutes);
            }

            // A valve's toggle sends a command only when the valve is not clearly where it should be, which includes a
            // valve neither clearly open nor clearly shut, so it is asked either way. A plug is asked only when it reads
            // otherwise, so one that is unavailable is not sent "off" on every pass.
            if ((device is ICustomClimateControlEntity || desiredOn != isOn) && await toggle(desiredOn))
            {
                if (device is ICustomClimateControlEntity)
                {
                    _valvesCommandedThisPass[entityId] = desiredOn;
                }

                _logger.LogInformation(
                    "Room {Room}: {Device} turned {State} (current {Current}°C, target {Target}°C, {Reason}{Rules}). Triggered by {Trigger}",
                    roomHeatingSchedule.Name, entityId, desiredOn ? "on" : "off", currentTemperature, deviceTarget.Temperature, deviceTarget.Reason,
                    wanting && !allowed ? "; held off by its device rules" : "", trigger);
            }

            anyHeating |= desiredOn;
            heatingFromBoiler |= desiredOn && device is ICustomClimateControlEntity;
            heatingFromElectric |= desiredOn && device is ICustomSwitchEntity;
        }

        // Ensure that our cached state is updated.
        _roomStates.TryGetValue(roomHeatingSchedule.Id, out RoomState? roomState);
        bool? previousHeatingActive = roomState?.HeatingActive;
        bool? previousHeatingFromBoiler = roomState?.HeatingFromBoiler;
        bool? previousHeatingFromElectric = roomState?.HeatingFromElectric;
        bool stateChanged = false;

        if (roomState == null)
        {
            roomState = new RoomState();
            stateChanged = true;
        }

        double? previousRoomTemperature = roomState.CurrentTemperature;
        double? previousTargetTemperature = roomState.TargetTemperature;
        int previousTrackId = roomState.ActiveScheduleTrackId;

        // The room shows the highest target any of its devices is aiming at, so a device pre-heating shows.
        roomState.RoomId = roomHeatingSchedule.Id;
        roomState.CurrentTemperature = currentTemperature;
        roomState.TargetTemperature = roomTarget.Temperature;
        roomState.HeatingActive = anyHeating;
        roomState.HeatingFromBoiler = heatingFromBoiler;
        roomState.HeatingFromElectric = heatingFromElectric;
        roomState.ActiveScheduleTrackId = roomTarget.Track?.Id ?? 0;
        roomState.LastUpdated = DateTimeOffset.UtcNow;
        RoomCapabilities previousCapabilities = roomState.Capabilities;
        string? previousDetectors = DescribeDetectorChoice(roomState.Occupancy);
        string previousDeviceSetup = DescribeDeviceSetup(roomState.Devices);
        roomState.Capabilities = GetRoomCapabilities(roomHeatingSchedule);
        roomState.Devices = GetDevicesForRoom(roomHeatingSchedule);
        roomState.Occupancy = DescribeOccupancy(roomHeatingSchedule);
        _roomStates[roomHeatingSchedule.Id] = roomState;

        // Upload when the temperature, the target or the track changed. Until 2026-10-19 the track was
        // compared after it had been overwritten (so never differed) and the target not at all, so after a
        // restart the UI showed no targets until some thermometer happened to change.
        if (roomState.CurrentTemperature != previousRoomTemperature
            || roomState.TargetTemperature != previousTargetTemperature
            || roomState.ActiveScheduleTrackId != previousTrackId
            || previousHeatingActive == null
            || roomState.HeatingActive != previousHeatingActive
            // The history records which source is heating, so a change of either is one even when the total is not.
            || roomState.HeatingFromBoiler != previousHeatingFromBoiler
            || roomState.HeatingFromElectric != previousHeatingFromElectric
            // Choosing a zone's presence detectors gains or loses its occupancy tracks, which the UI reads from here.
            // Until 2026-10-20 this was not compared, so a new choice reached the UI only when something else changed.
            || roomState.Capabilities != previousCapabilities
            || DescribeDetectorChoice(roomState.Occupancy) != previousDetectors
            // Likewise the Devices list: which devices a zone has and the rules on them, not their live readings.
            || DescribeDeviceSetup(roomState.Devices) != previousDeviceSetup)
        {
            stateChanged = true;
        }

        if (stateChanged)
        {
            roomState.LastUpdated = DateTimeOffset.UtcNow;
        }

        return stateChanged;
    }

    /// <summary>
    /// What the Devices list is made of, for spotting a change: each device, its role and the rules on it. Leaves
    /// out the readings (state, temperatures), which change constantly and have their own reasons to upload.
    /// </summary>
    private static string DescribeDeviceSetup(List<RoomDeviceDto> devices) =>
        string.Join('|', devices.Select(device =>
            $"{device.EntityId}/{device.Role}/{device.RulesAreDefault}/{device.HeldOffByRules}/{(device.Rules == null ? "" : JsonSerializer.Serialize(device.Rules))}"
            + $"/{device.PreHeatAuto}/{device.HeatingRateCelsiusPerHour}/{device.HeatingRateSamples}/{device.HeatingRateFromEntityId}"
            + $"/{(device.ValveHealth == null ? "" : JsonSerializer.Serialize(device.ValveHealth))}"));

    /// <summary>The zone's chosen detectors and whether they are the defaults, for spotting a change. Null when none is described.</summary>
    private static string? DescribeDetectorChoice(RoomOccupancyDto? occupancy) =>
        occupancy == null ? null : $"{occupancy.IsDefault}:{string.Join(',', occupancy.DetectorIds)}";

    /// <summary>Whether a device is heating: a plug switched on, or a valve that is clearly open (<see cref="IsValveOpen"/>).</summary>
    private static bool IsDeviceOn(object device) => device switch
    {
        ICustomSwitchEntity plug => plug.IsOn(),
        ICustomClimateControlEntity valve => IsValveOpen(valve),
        _ => false
    };

    private async Task<HeatingScheduleTrack?> FindCurrentActiveSchedule(HouseOccupancyState houseOccupancyState, RoomSchedule schedule, DateTime now, Days currentDay)
    {
        TimeSpan currentTime = now.TimeOfDay;
        HeatingScheduleTrack? bestTrack = null;

        // Look through schedules for today where TargetTime has already passed
        foreach (HeatingScheduleTrack track in schedule.ScheduleTracks)
        {
            // Check if valid for today
            if (track.Days != Days.Unspecified && (track.Days & currentDay) == 0)
                continue;

            // Has this schedule's target time passed?
            if (track.TargetTime.ToTimeSpan() <= currentTime)
            {
                // Check special conditions
                if (!await MeetsSpecialConditions(houseOccupancyState, schedule, track))
                    continue;

                // Is this the latest qualifying schedule?
                if (bestTrack == null || track.TargetTime > bestTrack.TargetTime)
                {
                    bestTrack = track;
                }
            }
        }

        // If no schedule found for today, look at yesterday's schedules (they wrap to today)
        if (bestTrack == null)
        {
            Days yesterdayDay = GetPreviousDay(currentDay);

            foreach (HeatingScheduleTrack track in schedule.ScheduleTracks)
            {
                // Check if valid for yesterday
                if (track.Days != Days.Unspecified && (track.Days & yesterdayDay) == 0)
                    continue;

                // Check special conditions
                if (!await MeetsSpecialConditions(houseOccupancyState, schedule, track))
                    continue;

                // Find the latest schedule from yesterday
                if (bestTrack == null || track.TargetTime > bestTrack.TargetTime)
                {
                    bestTrack = track;
                }
            }
        }

        return bestTrack;
    }

    /// <summary>
    /// The tracks that would be running now but for their room-occupancy condition (owner, 2026-10-21): due today
    /// (started, on a day it runs, for the house's Home/Away mode) and no earlier than the track that is actually
    /// active, so a track that a later one has superseded is not "waiting". With nothing due today, yesterday's tracks
    /// that would have carried over, as <see cref="FindCurrentActiveSchedule"/> does. Empty while a boost runs, since
    /// no track applies then, and for a room with nothing to switch.
    /// </summary>
    private async Task<List<int>> FindTracksWaitingForOccupancyAsync(HouseOccupancyState houseOccupancyState, RoomSchedule schedule)
    {
        if (IsBoostRunning(schedule) || GetSwitchesForRoom(schedule).Length == 0)
        {
            return [];
        }

        DateTime now = _timeProvider.GetLocalNow().DateTime;
        Days today = ToDays(now.DayOfWeek);
        TimeSpan currentTime = now.TimeOfDay;
        HeatingScheduleTrack? active = await FindCurrentActiveSchedule(houseOccupancyState, schedule, now, today);
        bool activeIsToday = active != null && RunsOn(active, today) && active.TargetTime.ToTimeSpan() <= currentTime;

        List<int> waiting = [];
        bool anyDueToday = false;
        foreach (HeatingScheduleTrack track in schedule.ScheduleTracks)
        {
            if (!RunsOn(track, today) || track.TargetTime.ToTimeSpan() > currentTime
                || !await MeetsSpecialConditions(houseOccupancyState, schedule, track, ignoreRoomPresence: true))
            {
                continue;
            }

            anyDueToday = true;
            if ((!activeIsToday || track.TargetTime >= active!.TargetTime) && !await MeetsSpecialConditions(houseOccupancyState, schedule, track))
            {
                waiting.Add(track.Id);
            }
        }

        if (!anyDueToday)
        {
            Days yesterday = GetPreviousDay(today);
            foreach (HeatingScheduleTrack track in schedule.ScheduleTracks)
            {
                if (RunsOn(track, yesterday)
                    && (active == null || track.TargetTime >= active.TargetTime)
                    && await MeetsSpecialConditions(houseOccupancyState, schedule, track, ignoreRoomPresence: true)
                    && !await MeetsSpecialConditions(houseOccupancyState, schedule, track))
                {
                    waiting.Add(track.Id);
                }
            }
        }

        return [.. waiting.Order()];
    }

    private static bool RunsOn(HeatingScheduleTrack track, Days day) => track.Days == Days.Unspecified || (track.Days & day) != 0;

    /// <summary>
    /// Today's tracks still to come that are warmer than now and whose conditions hold, earliest first: what a
    /// device can pre-heat for. Only the earliest one within a device's pre-heat counts (see RoomTarget.For).
    /// Pre-heat is per device since 2026-10-19; a track's own RampUpMinutes is no longer read.
    /// </summary>
    private async Task<List<(TimeSpan StartsAt, HeatingScheduleTrack Track)>> FindUpcomingWarmerTracks(
        HouseOccupancyState houseOccupancyState, RoomSchedule schedule, DateTime now, Days currentDay, double currentActiveTemperature)
    {
        TimeSpan currentTime = now.TimeOfDay;
        List<(TimeSpan StartsAt, HeatingScheduleTrack Track)> upcoming = [];

        foreach (HeatingScheduleTrack track in schedule.ScheduleTracks)
        {
            if (track.Days != Days.Unspecified && (track.Days & currentDay) == 0)
                continue;

            TimeSpan startsAt = track.TargetTime.ToTimeSpan();
            if (startsAt <= currentTime || track.Temperature <= currentActiveTemperature)
                continue;

            // Only look up presence etc. for tracks within the longest pre-heat any device can have.
            if (currentTime < startsAt - TimeSpan.FromMinutes(DeviceRulesDto.LongestPreHeatMinutes))
                continue;

            if (!await MeetsSpecialConditions(houseOccupancyState, schedule, track))
                continue;

            upcoming.Add((startsAt, track));
        }

        return [.. upcoming.OrderBy(u => u.StartsAt)];
    }

    private static Days GetPreviousDay(Days currentDay)
    {
        return currentDay switch
        {
            Days.Monday => Days.Sunday,
            Days.Tuesday => Days.Monday,
            Days.Wednesday => Days.Tuesday,
            Days.Thursday => Days.Wednesday,
            Days.Friday => Days.Thursday,
            Days.Saturday => Days.Friday,
            Days.Sunday => Days.Saturday,
            _ => Days.Monday
        };
    }

    private static Func<bool, Task<bool>>? GetOnToggleFuncForSingleDevice(object roomControllDevice)
    {
        if (roomControllDevice is ICustomSwitchEntity plug)
        {
            return async (value) =>
            {
                if (value && !plug.IsOn())
                {
                    plug.TurnOn();
                    return true;
                }
                else if (!value && !plug.IsOff())
                {
                    plug.TurnOff();
                    return true;
                }

                return false;
            };
        }
        else if (roomControllDevice is ICustomClimateControlEntity climateControl)
        {
            return async (value) =>
            {
                // With no reading of its own there is nothing to set the valve relative to.
                if (climateControl.CurrentTemperature is not double reading)
                {
                    return false;
                }

                // A valve neither clearly open nor clearly shut is sent whichever it should be.
                if (value && !IsValveOpen(climateControl))
                {
                    climateControl.SetTargetTemperature(reading + ValveCommandOffset);
                    return true;
                }
                else if (!value && !IsValveShut(climateControl))
                {
                    climateControl.SetTargetTemperature(reading - ValveCommandOffset);
                    return true;
                }

                return false;
            };
        }
        else
        {
            return null;
        }
    }

    private object[] GetSwitchesForRoom(RoomSchedule roomHeatingSchedule)
    {
        return roomHeatingSchedule.Name.Trim().ToLower() switch
        {
            // Heater plugs are listed bare: whether each may run is decided by its device rules
            // (DeviceRulesEvaluator, defaults in DefaultDeviceRules), not by a wrapper on the switch.
            "kitchen" => [_namedEntities.KitchenHeaterSmartPlugOnOff],

            // The dining room and the den each split into two independently scheduled
            // zones: a desk (heater plug, presence-aware) and the room itself (radiator).
            // See the Heating section of CLAUDE.md.
            "dining desk" => [_namedEntities.DiningRoomHeaterSmartPlugOnOff],
            "dining room" => [_namedEntities.DiningRoomRadiatorThermostat],
            "games desk" => [_namedEntities.GamesRoomHeaterSmartPlugOnOff],

            // The den's two radiators (paired 2026-10-18).
            "den" => [_namedEntities.DenRadiator1Thermostat, _namedEntities.DenRadiator2Thermostat],

            "living room" => [_namedEntities.LivingRoomRadiatorThermostat],
            "downstairs bathroom" => [],
            // Thermometer only (owner, 2026-10-20): nothing to drive, so no boost, schedules or share link in the UI.
            "hallway" => [],
            "bedroom 1" => [_namedEntities.Bedroom1HeaterSmartPlugOnOff, _namedEntities.Bedroom1RadiatorThermostat],
            "bedroom 2" => [_namedEntities.Bedroom2RadiatorThermostat],
            "bedroom 3" => [_namedEntities.Bedroom3RadiatorThermostat],
            // A towel rail on the boiler's circuit with no valve (owner, 2026-10-20): it cannot be switched, but the
            // room can be heated by running the boiler, so it has a target and calls for the boiler like a valve
            // room. Until then it had nothing here; before 2026-10-19 it had a dummy switch, which offered
            // controls that did nothing. The towel rail is real hardware and its demand really runs the boiler.
            "upstairs bathroom" => [TowelRail.UpstairsBathroom],
            _ => []
        };
    }

    /// <summary>The room's temperature, or null when it is unknown: no thermometer, unavailable, or gone silent.</summary>
    private double? GetCurrentTemperatureForRoom(RoomSchedule roomHeatingSchedule)
    {
        ICustomNumericSensorEntity? thermometer = GetThermometerForRoom(roomHeatingSchedule);
        return thermometer == null || _silentThermometers.ContainsKey(thermometer.EntityId) ? null : thermometer.State;
    }

    /// <summary>
    /// Finds which room thermometers have gone silent (<see cref="ThermometerSilentAfter"/>), logs each going silent and
    /// coming back once, and marks every room that reads one. Returns whether any room's mark changed, for the upload.
    /// </summary>
    private async Task<bool> RefreshSilentThermometersAsync(RoomSchedules schedules)
    {
        if (_thermometerReports == null)
        {
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        foreach (ICustomNumericSensorEntity thermometer in schedules.Rooms.Select(GetThermometerForRoom).OfType<ICustomNumericSensorEntity>().DistinctBy(t => t.EntityId))
        {
            // Unknown (ZHA unreachable, or not a ZHA device) is taken as working: a check that cannot run must not stop the heating.
            DateTimeOffset? reportedAt = await _thermometerReports.LastHeardFromAsync(thermometer.EntityId);
            bool silent = reportedAt is { } at && now - at > ThermometerSilentAfter;
            bool wasSilent = _silentThermometers.ContainsKey(thermometer.EntityId);
            if (silent && !wasSilent)
            {
                _silentThermometers[thermometer.EntityId] = reportedAt!.Value;
                _logger.LogWarning(
                    "Thermometer {Entity} has not been heard from since {Since:HH:mm} ({Minutes:F0} minutes; last reading {Reading}°C). Its zone's temperature is taken as unknown, so the zone gets no heat until it reports again. Press its button, or take its battery out and put it back",
                    thermometer.EntityId, reportedAt.Value.ToLocalTime(), (now - reportedAt.Value).TotalMinutes, thermometer.State);
            }
            else if (!silent && wasSilent)
            {
                _silentThermometers.Remove(thermometer.EntityId);
                _logger.LogInformation("Thermometer {Entity} is reporting again ({Reading}°C)", thermometer.EntityId, thermometer.State);
            }
        }

        bool changed = false;
        foreach (RoomSchedule room in schedules.Rooms)
        {
            if (!_roomStates.TryGetValue(room.Id, out RoomState? state))
            {
                continue;
            }

            DateTimeOffset? silentSince = GetThermometerForRoom(room) is { } thermometer && _silentThermometers.TryGetValue(thermometer.EntityId, out DateTimeOffset lastReport)
                ? lastReport
                : null;
            if (state.ThermometerSilentSince != silentSince)
            {
                state.ThermometerSilentSince = silentSince;
                state.CurrentTemperature = GetCurrentTemperatureForRoom(room);
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// A zone with devices whose temperature is unknown (its thermometer unavailable or silent) gets no heat: its heater
    /// plugs are switched off and its valves shut. Until 2026-10-31 such a zone was skipped and its devices left as they
    /// were, so a heater that was on stayed on. It does not call for the boiler either: <see cref="DecideBoiler"/> finds
    /// no target for it. A valve waiting for the boiler is left alone, as ever. Returns whether the room's state changed.
    /// </summary>
    private async Task<bool> StopHeatingWithoutAReadingAsync(RoomSchedule room, string trigger)
    {
        foreach (object device in GetSwitchesForRoom(room))
        {
            string? entityId = EntityIdOf(device);
            Func<bool, Task<bool>>? toggle = GetOnToggleFuncForSingleDevice(device);
            if (entityId == null || toggle == null)
            {
                continue;
            }

            _devicesWantingHeat[entityId] = false;
            SetHeldOffByRules(entityId, false);
            bool mayBeHeating = device is ICustomClimateControlEntity valveToShut ? !IsValveShut(valveToShut) : IsDeviceOn(device);
            if (mayBeHeating && !IsWaitingForBoiler(device) && await toggle(false))
            {
                if (device is ICustomClimateControlEntity)
                {
                    _valvesCommandedThisPass[entityId] = false;
                }

                _logger.LogWarning(
                    "Room {Room}: {Device} turned off, because the room's temperature is unknown (its thermometer is unavailable or silent). Triggered by {Trigger}",
                    room.Name, entityId, trigger);
            }
        }

        if (!_roomStates.TryGetValue(room.Id, out RoomState? state) || !state.HeatingActive)
        {
            return false;
        }

        state.HeatingActive = false;
        state.HeatingFromBoiler = false;
        state.HeatingFromElectric = false;
        state.LastUpdated = DateTimeOffset.UtcNow;
        return true;
    }

    private ICustomNumericSensorEntity? GetThermometerForRoom(RoomSchedule roomHeatingSchedule)
    {
        return roomHeatingSchedule.Name.Trim().ToLower() switch
        {
            "kitchen" => _namedEntities.KitchenTemperature,

            // Both dining zones read the same physical thermometer — there is only one in
            // that room. They differ in what they drive, not in what they sense. The den
            // has its own room thermometer (since 2026-10-19), separate from Ste's desk.
            "dining desk" => _namedEntities.DiningRoomClimateTemperature,
            "dining room" => _namedEntities.DiningRoomClimateTemperature,
            "games desk" => _namedEntities.GamesRoomDeskTemperature,
            "den" => _namedEntities.DenClimateTemperature,

            // A thermometer and nothing to drive (owner, 2026-10-20): the zone just reports the hallway's temperature.
            "hallway" => _namedEntities.HallwayClimateTemperature,

            "living room" => _namedEntities.LivingRoomClimateTemperature,
            "downstairs bathroom" => null,
            "bedroom 1" => _namedEntities.Bedroom1Temperature,
            "bedroom 2" => _namedEntities.Bedroom2Temperature,
            "bedroom 3" => _namedEntities.Bedroom3Temperature,
            "upstairs bathroom" => _namedEntities.UpstairsBathroomTemperature,
            _ => null
        };
    }

    private async Task<bool> MeetsSpecialConditions(HouseOccupancyState houseOccupancyState, RoomSchedule roomSchedule, HeatingScheduleTrack heatingScheduleTrack, bool ignoreRoomPresence = false)
    {
        bool meetsAllConditions = true;

        // Legacy tracks may not have either of these set, in which case assume they are for occupied only.
        bool trackForHouseOccupied = (heatingScheduleTrack.Conditions & ConditionType.HouseOccupied) != 0
            || ((heatingScheduleTrack.Conditions & ConditionType.HouseOccupied) == 0 && (heatingScheduleTrack.Conditions & ConditionType.HouseUnoccupied) == 0);

        bool trackForHouseUnoccupied = (heatingScheduleTrack.Conditions & ConditionType.HouseUnoccupied) != 0;

        // Don't count the track if it doesn't meet the house occupancy.
        if (houseOccupancyState == HouseOccupancyState.Home && !trackForHouseOccupied)
        {
            return false;
        }

        if (houseOccupancyState == HouseOccupancyState.Away && !trackForHouseUnoccupied)
        {
            return false;
        }

        // From this pass's presence snapshot (PrepareDeviceRulesAsync), so every track and device sees the same answer
        // and each detector is checked only once.
        bool roomInUse = _presenceInUse.TryGetValue(roomSchedule.Name.Trim(), out bool inUse) && inUse;

        // Whether the track would run if its room-occupancy condition were not there (FindTracksWaitingForOccupancyAsync).
        if (ignoreRoomPresence)
        {
            return true;
        }

        if (heatingScheduleTrack.Conditions.HasFlag(ConditionType.RoomInUse))
        {
            meetsAllConditions &= roomInUse;
        }

        if (heatingScheduleTrack.Conditions.HasFlag(ConditionType.RoomNotInUse))
        {
            meetsAllConditions &= !roomInUse;
        }

        // All conditions must be met (AND logic)
        if (!meetsAllConditions)
        {
            return false;
        }

        return true;
    }

    private RoomCapabilities GetRoomCapabilities(RoomSchedule room)
    {
        return (GetSwitchesForRoom(room).Length != 0 ? RoomCapabilities.CanSetTemperature : RoomCapabilities.None)
             | (_presenceService.CanDetectIfRoomInUse(room.Name) ? RoomCapabilities.CanDetectRoomOccupancy : RoomCapabilities.None);
    }

    /// <summary>
    /// Every entity a zone is bound to, read from the same switches that bind it, so the list shown in the UI
    /// cannot drift from what the heating code actually drives and reads.
    /// </summary>
    private List<RoomDeviceDto> GetDevicesForRoom(RoomSchedule room)
    {
        List<RoomDeviceDto> devices = [];

        ICustomNumericSensorEntity? thermometer = GetThermometerForRoom(room);
        if (thermometer != null)
        {
            devices.Add(DescribeDevice(thermometer.EntityId, RoomDeviceRoles.Thermometer));
        }

        foreach (object device in GetSwitchesForRoom(room))
        {
            switch (device)
            {
                case ICustomClimateControlEntity valve:
                    RoomDeviceDto valveDevice = DescribeDevice(valve.EntityId, RoomDeviceRoles.RadiatorValve);
                    valveDevice.CurrentTemperature = valve.CurrentTemperature;
                    valveDevice.TargetTemperature = valve.TargetTemperature;
                    AttachRules(valveDevice);
                    AttachWarmUp(valveDevice, room, isRadiatorValve: true);
                    AttachValveHealth(valveDevice);
                    devices.Add(valveDevice);
                    break;
                case ICustomSwitchEntity plug:
                    RoomDeviceDto plugDevice = DescribeDevice(plug.EntityId, RoomDeviceRoles.HeaterPlug);
                    AttachRules(plugDevice);
                    AttachWarmUp(plugDevice, room, isRadiatorValve: false);
                    devices.Add(plugDevice);
                    break;
                case TowelRail rail:
                    // Not in Home Assistant, so nothing to look up. Its state is the boiler's, when the app runs it.
                    devices.Add(new RoomDeviceDto
                    {
                        EntityId = rail.Id,
                        Role = RoomDeviceRoles.TowelRail,
                        Name = rail.Name,
                        State = _lastSeenBoilerControlPath == BoilerControlPath.Relay ? (IsTowelRailHot() ? "on" : "off") : null
                    });
                    break;
            }
        }

        foreach ((string entityId, string role) in _presenceService.GetPresenceDevices(room.Name))
        {
            devices.Add(_presenceService.DescribeOwnDevice(entityId) ?? DescribeDevice(entityId, role));
        }

        return devices;
    }

    /// <summary>Publishes the rules currently applied to a drivable device, so the UI can show and edit them.</summary>
    private void AttachRules(RoomDeviceDto device)
    {
        device.Rules = GetRulesFor(device.EntityId);
        device.RulesAreDefault = _deviceRulesAreDefault;
        device.HeldOffByRules = _devicesHeldOffByRules.Contains(device.EntityId);
    }

    private void SetHeldOffByRules(string entityId, bool heldOff)
    {
        if (heldOff)
        {
            _devicesHeldOffByRules.Add(entityId);
        }
        else
        {
            _devicesHeldOffByRules.Remove(entityId);
        }
    }

    /// <summary>
    /// Publishes how fast a radiator valve or heater plug has warmed its room and how long it would likely take to
    /// reach the next warmer schedule track, so the UI can say what an Auto pre-heat amounts to (owner, 2026-10-20;
    /// heater plugs since 2026-10-21).
    /// </summary>
    private void AttachWarmUp(RoomDeviceDto valveDevice, RoomSchedule room, bool isRadiatorValve)
    {
        valveDevice.PreHeatAuto = DeviceRulesDto.IsAutoPreHeat(GetRulesFor(valveDevice.EntityId), isRadiatorValve);

        // The rate Auto goes by, which for an unmeasured valve may be another valve's in the zone.
        string rateSource = WarmUpRateSourceFor(room, valveDevice.EntityId, isRadiatorValve) ?? valveDevice.EntityId;
        valveDevice.HeatingRateFromEntityId = string.Equals(rateSource, valveDevice.EntityId, StringComparison.OrdinalIgnoreCase) ? null : rateSource;

        double? rate = _warmUpRates?.RateFor(rateSource);
        valveDevice.HeatingRateSamples = _warmUpRates?.SampleCount(rateSource) ?? 0;
        valveDevice.HeatingRateCelsiusPerHour = rate == null ? null : Math.Round(rate.Value, 2);

        double? roomTemperature = GetCurrentTemperatureForRoom(room);
        if (rate == null || roomTemperature == null)
        {
            return;
        }

        double? nextTarget = NextWarmerTrackTemperature(room, _timeProvider.GetLocalNow().DateTime, roomTemperature.Value);
        if (nextTarget != null)
        {
            valveDevice.WarmUpMinutes = _warmUpRates?.MinutesToRise(rateSource, nextTarget.Value - roomTemperature.Value);
        }
    }

    /// <summary>
    /// The temperature of the next schedule track, today after now or else tomorrow, that is warmer than the room is
    /// now: what a warm-up estimate is measured against. Conditions (presence and the like) are ignored, since this is
    /// only a guide to how long the radiator needs, not a prediction of which track will run.
    /// </summary>
    internal static double? NextWarmerTrackTemperature(RoomSchedule room, DateTime now, double roomTemperature)
    {
        for (int dayOffset = 0; dayOffset <= 1; dayOffset++)
        {
            Days day = ToDays(now.AddDays(dayOffset).DayOfWeek);
            foreach (HeatingScheduleTrack track in room.ScheduleTracks.OrderBy(t => t.TargetTime))
            {
                if (track.Days != Days.Unspecified && (track.Days & day) == 0)
                    continue;

                if (dayOffset == 0 && track.TargetTime.ToTimeSpan() <= now.TimeOfDay)
                    continue;

                if (track.Temperature > roomTemperature + HysteresisOffset)
                    return track.Temperature;
            }
        }

        return null;
    }

    private static Days ToDays(DayOfWeek dayOfWeek) => dayOfWeek switch
    {
        DayOfWeek.Monday => Days.Monday,
        DayOfWeek.Tuesday => Days.Tuesday,
        DayOfWeek.Wednesday => Days.Wednesday,
        DayOfWeek.Thursday => Days.Thursday,
        DayOfWeek.Friday => Days.Friday,
        DayOfWeek.Saturday => Days.Saturday,
        DayOfWeek.Sunday => Days.Sunday,
        _ => Days.Everyday
    };

    private RoomDeviceDto DescribeDevice(string entityId, string role)
    {
        RoomDeviceDto device = new() { EntityId = entityId, Role = role };

        try
        {
            EntityState? state = _ha.GetState(entityId);
            device.State = state?.State;

            JsonElement? attributes = state?.AttributesJson;
            if (attributes.HasValue && attributes.Value.ValueKind == JsonValueKind.Object)
            {
                if (attributes.Value.TryGetProperty("friendly_name", out JsonElement name) && name.ValueKind == JsonValueKind.String)
                {
                    device.Name = name.GetString();
                }

                if (attributes.Value.TryGetProperty("unit_of_measurement", out JsonElement unit) && unit.ValueKind == JsonValueKind.String)
                {
                    device.Unit = unit.GetString();
                }
            }
        }
        catch (Exception ex)
        {
            // The list is for display; a malformed entity must never stop the room state being published.
            _logger.LogDebug(ex, "Could not read state for {EntityId}", entityId);
        }

        return device;
    }

    public static int MinutesUntil(TimeSpan from, TimeSpan to)
    {
        // If 'to' is later in the same day
        if (to >= from)
        {
            return (int)(to - from).TotalMinutes;
        }
        else
        {
            // Wrap to next day: add 24h
            return (int)((to - from + TimeSpan.FromDays(1)).TotalMinutes);
        }
    }

    /// <summary>
    /// Reads the boiler control path. Entering relay mode (at startup, or from the boiler thermostat), the app carries on
    /// from what the relay is doing, so a restart does not switch a running boiler off and on again. Leaving it, the
    /// relay is switched off once, so it cannot keep the boiler running while the house is meant to be on its thermostat.
    /// </summary>
    private async Task<BoilerControlPath> UpdateBoilerControlPathAsync(string trigger)
    {
        BoilerControlPath controlPath = await GetBoilerControlPathAsync();
        BoilerControlPath? previousControlPath = _lastSeenBoilerControlPath;
        _lastSeenBoilerControlPath = controlPath;
        if (controlPath == previousControlPath)
        {
            return controlPath;
        }

        // Logged once per change of mode: this runs on every evaluation pass.
        if (controlPath == BoilerControlPath.BoilerThermostat)
        {
            _logger.LogInformation(
                "Boiler control is DISABLED: the boiler is run by hand with its thermostat, so the app leaves it alone. Room-level control (valves and heater plugs) continues as normal. Triggered by {Trigger}",
                trigger);
            if (previousControlPath == BoilerControlPath.Relay && ReadRelayState() == true)
            {
                _logger.LogInformation("Switching the boiler relay off, now that the app no longer runs the boiler");
                await _namedEntities.BoilerRelay.TurnOffConfirmedAsync();
            }

            _boilerOn = false;
            _boilerOnSince = null;
            _lastRelayCommand = null;
            return controlPath;
        }

        _boilerOn = ReadRelayState() == true;
        _boilerOnSince = RelayLastChanged();
        _lastRelayCommand = null;
        _logger.LogInformation(
            "Boiler control is ENABLED: the app runs the boiler through its relay, which is {State}. Carrying on from there. Triggered by {Trigger}",
            ReadRelayState() switch { true => "on", false => "off", null => "unavailable" }, trigger);
        return controlPath;
    }

    /// <summary>
    /// Relay mode only. Turns the boiler on or off from what the rooms want this pass, before any valve has moved, so
    /// the rooms can then move their valves only if there will be hot water behind them. The relay itself is switched
    /// straight after (<see cref="EnsureBoilerRelayAsync"/>).
    /// </summary>
    private void DecideBoiler(RoomSchedules schedules, Dictionary<int, RoomTarget> targets, string trigger)
    {
        // Sum how far each room with a radiator valve is below its target. A room at or above its
        // target contributes nothing: it is disregarded, not a credit against the cold rooms.
        List<(string RoomName, double Deficit)> roomsBelowTarget = [];
        // A running boost starts the boiler on its own, whatever the total (owner, 2026-10-19).
        List<string> boostedRoomsCalling = [];
        // So does a room someone is in: its active track needs "room in use", which is only selected while the
        // room's presence says so (the den's TV, a desk). Empty rooms still wait for the total (owner, 2026-10-19).
        List<string> occupiedRoomsCalling = [];
        double totalDeficit = 0;
        // Calling rooms that can help start the boiler: all of them but those about to stop needing heat.
        bool anyRoomCallingToStart = false;

        _roomsCallingForHeat.RemoveWhere(id => !schedules.Rooms.Exists(r => r.Id == id));

        foreach (RoomSchedule roomSchedule in schedules.Rooms)
        {
            // Only valves their device rules currently allow can take heat from the boiler; a room whose
            // valves are all held off by their rules adds no demand.
            object[] devices = GetSwitchesForRoom(roomSchedule);
            List<ICustomClimateControlEntity> radiatorValves = [.. devices.OfType<ICustomClimateControlEntity>().Where(IsDeviceAllowed)];
            // A towel rail has no valve and is always open, so it always takes heat (owner, 2026-10-20).
            List<object> boilerRadiators = [.. radiatorValves, .. devices.OfType<TowelRail>()];

            // A room with no such radiator, or no reading or target, has no known demand.
            if (boilerRadiators.Count == 0 || !targets.TryGetValue(roomSchedule.Id, out RoomTarget? target))
            {
                _roomsCallingForHeat.Remove(roomSchedule.Id);
                continue;
            }

            // The room's demand on the boiler is its radiators' target, brought forward by their own pre-heat:
            // a radiator pre-heating for a warmer track calls for the boiler from the start of its pre-heat.
            DeviceTarget valveTarget = boilerRadiators.Select(radiator => TargetFor(roomSchedule, target, radiator)).MaxBy(t => t.Temperature)!;
            double current = target.CurrentTemperature;
            // A room about to stop needing heat neither starts the boiler nor adds to the total that would. A radiator
            // pre-heating is aiming past the schedule's next step, so that step does not stop it. This only holds back a
            // start: a boiler already on carries on until the room really stops calling, and the wait is over within
            // BoilerStartLookAhead, when the target has changed or the room has become a real demand again.
            bool heatStopsSoon = target.HeatStopsSoon != null && valveTarget.Track == target.Base.Track;
            if (valveTarget.Temperature > current && !heatStopsSoon)
            {
                double deficit = valveTarget.Temperature - current;
                roomsBelowTarget.Add((roomSchedule.Name, deficit));
                totalDeficit += deficit;
            }

            if (current <= valveTarget.Temperature - HysteresisOffset)
            {
                _roomsCallingForHeat.Add(roomSchedule.Id);
            }
            else if (current >= valveTarget.Temperature + HysteresisOffset)
            {
                // The same point at which the room's valve shuts, so a room calls for the boiler exactly while its
                // valve wants heat, and a run takes the room to the top of its band, not just to its target.
                _roomsCallingForHeat.Remove(roomSchedule.Id);
            }

            if (heatStopsSoon)
            {
                if (!_boilerOn && _roomsCallingForHeat.Contains(roomSchedule.Id) && _roomsLoggedAsStoppingSoon.Add(roomSchedule.Id))
                {
                    _logger.LogInformation(
                        "Room {Room} is not counted towards starting the boiler: {Why}. Triggered by {Trigger}",
                        roomSchedule.Name, target.HeatStopsSoon, trigger);
                }

                continue;
            }

            _roomsLoggedAsStoppingSoon.Remove(roomSchedule.Id);

            // Only a room still short of its target can start the boiler: one between its target and the top of its
            // band is still calling, to finish a run that is on, but is not a reason to begin one.
            if (_roomsCallingForHeat.Contains(roomSchedule.Id) && current < valveTarget.Temperature)
            {
                anyRoomCallingToStart = true;
                // A radiator pre-heating for a "ready by" boost starts the boiler like a running boost: it was given the
                // time to arrive by, so it must not wait for the total deficit.
                if (IsBoostRunning(roomSchedule) || valveTarget.IsBoostPreHeat)
                {
                    boostedRoomsCalling.Add(roomSchedule.Name);
                }
                else if (valveTarget.Track is { } track && track.Conditions.HasFlag(ConditionType.RoomInUse))
                {
                    occupiedRoomsCalling.Add(roomSchedule.Name);
                }
            }
        }

        bool deficitReached = totalDeficit >= BoilerDeficitThresholdCelsius;
        bool roomsWantItOn = anyRoomCallingToStart && (deficitReached || boostedRoomsCalling.Count > 0 || occupiedRoomsCalling.Count > 0);

        if (_boilerOn && _boilerOnForExercise)
        {
            // On only for the valve exercise: off again, unless the rooms would have turned it on themselves.
            _boilerOnForExercise = false;
            if (roomsWantItOn)
            {
                _logger.LogInformation("Boiler left ON after the valve exercise: the rooms need it. Triggered by {Trigger}", trigger);
            }
            else
            {
                SetBoiler(false);
                _logger.LogInformation("Boiler turned OFF after the valve exercise. Triggered by {Trigger}", trigger);
            }
        }
        else if (!_boilerOn && roomsWantItOn)
        {
            string why = deficitReached ? "deficit reached the threshold"
                : boostedRoomsCalling.Count > 0 ? $"boost running in {string.Join(", ", boostedRoomsCalling)}"
                : $"in use: {string.Join(", ", occupiedRoomsCalling)}";
            SetBoiler(true);
            _logger.LogInformation(
                "Boiler turned ON ({Why}; total deficit {Deficit:0.0}°C, threshold {Threshold}°C). Triggered by {Trigger}. Rooms: {Rooms}",
                why,
                totalDeficit, BoilerDeficitThresholdCelsius, trigger,
                string.Join(", ", roomsBelowTarget.Select(r => $"{r.RoomName} ({r.Deficit:0.0}°C)")));
        }
        else if (_boilerOn && _roomsCallingForHeat.Count == 0)
        {
            // No room is calling for heat. The valves are left where they are (see _valvesWaitForBoiler).
            SetBoiler(false);
            _logger.LogInformation("Boiler turned OFF (no room with a radiator valve or towel rail is calling for heat). Triggered by {Trigger}", trigger);
        }
    }

    /// <summary>What the app wants the boiler to do from now on. The relay is put that way by <see cref="EnsureBoilerRelayAsync"/>.</summary>
    private void SetBoiler(bool on)
    {
        _boilerOn = on;
        _boilerOnSince = _timeProvider.GetUtcNow();
    }

    /// <summary>
    /// Puts the boiler relay in the state the app wants the boiler in, at every check (owner, 2026-10-31): a relay switched
    /// from Home Assistant or the 3D view, a command that never arrived, or a relay that came back from a power cut the
    /// other way is put right at the next pass. A relay's commands can be repeated without harm, unlike the fingerbot's
    /// presses of a toggle, so it is simply told again; but not while Home Assistant may not yet have reported the last
    /// command (<see cref="RelayReportGrace"/>). Commands go out once each, not through the retry layer: the next pass is
    /// the retry.
    /// </summary>
    private async Task EnsureBoilerRelayAsync(string trigger)
    {
        bool? relay = ReadRelayState();
        if (relay == null)
        {
            if (!_hasLoggedRelayUnavailable)
            {
                _logger.LogWarning(
                    "The boiler relay is unavailable, so the boiler cannot be switched {State}. Trying again at every check. Triggered by {Trigger}",
                    _boilerOn ? "on" : "off", trigger);
                _hasLoggedRelayUnavailable = true;
            }

            return;
        }

        if (_hasLoggedRelayUnavailable)
        {
            _logger.LogInformation("The boiler relay is available again, and reads {State}", relay.Value ? "on" : "off");
            _hasLoggedRelayUnavailable = false;
        }

        if (relay.Value == _boilerOn)
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_lastRelayCommand is { } last && last.On == _boilerOn && now - last.At < RelayReportGrace)
        {
            return;
        }

        if (_lastRelayCommand?.On == _boilerOn || _boilerOn == _boilerWasOnAtStartOfPass)
        {
            // Not this pass's decision: the relay has gone the other way since the app last set it, or never got there.
            _logger.LogWarning(
                "The boiler relay reads {Actual}, but the boiler should be {Wanted}: switching it {Wanted} again. Triggered by {Trigger}",
                relay.Value ? "on" : "off", _boilerOn ? "on" : "off", _boilerOn ? "on" : "off", trigger);
        }

        _lastRelayCommand = (_boilerOn, now);
        bool accepted = _boilerOn
            ? await _namedEntities.BoilerRelay.TurnOnConfirmedAsync()
            : await _namedEntities.BoilerRelay.TurnOffConfirmedAsync();
        if (!accepted)
        {
            _logger.LogWarning(
                "Home Assistant reported switching the boiler relay {State} as failed. It is checked again at the next pass",
                _boilerOn ? "on" : "off");
        }
    }

    /// <summary>
    /// Tells the notification service what the heating looks like after this pass: zones whose thermometer is silent,
    /// valves with a fault flagged, and whether the boiler relay is unavailable while the app is meant to run the boiler.
    /// Only reads; nothing about the heating depends on it.
    /// </summary>
    private void PublishHeatingFacts(RoomSchedules? schedules)
    {
        if (_heatingFacts == null || schedules == null)
        {
            return;
        }

        List<Notifications.SilentThermometer> silent = [];
        List<Notifications.ValveFinding> findings = [];
        foreach (RoomSchedule room in schedules.Rooms)
        {
            if (!_roomStates.TryGetValue(room.Id, out RoomState? state))
            {
                continue;
            }

            string label = Notifications.RoomNaming.Label(room.Name, room.DisplayName);
            if (state.ThermometerSilentSince is { } since)
            {
                silent.Add(new Notifications.SilentThermometer(Notifications.RoomNaming.Key(room.Name), label, since));
            }

            foreach (RoomDeviceDto device in state.Devices.Where(d => d.Role == RoomDeviceRoles.RadiatorValve))
            {
                foreach (ValveHealthIssueDto issue in device.ValveHealth ?? [])
                {
                    if (issue.Flagged)
                    {
                        findings.Add(new Notifications.ValveFinding(device.EntityId, device.Name ?? device.EntityId, label, issue.Kind));
                    }
                }
            }
        }

        bool relayMode = _lastSeenBoilerControlPath == BoilerControlPath.Relay;
        _heatingFacts.Set(new Notifications.HeatingFactsSnapshot(relayMode, relayMode && ReadRelayState() == null, silent, findings));
    }

    /// <summary>The boiler relay's reported state, or null when it is unavailable or unknown.</summary>
    private bool? ReadRelayState()
    {
        if (_namedEntities.BoilerRelay.IsOn())
            return true;
        if (_namedEntities.BoilerRelay.IsOff())
            return false;
        return null;
    }

    /// <summary>
    /// When Home Assistant last saw the relay change, for "Boiler on since" after a restart, or null if unknown. HA rewrites
    /// it when it restarts (HOME-ASSISTANT.md gotcha 3), so it is only an indication.
    /// </summary>
    private DateTimeOffset? RelayLastChanged()
    {
        if (_ha.GetState(_namedEntities.BoilerRelay.EntityId)?.LastChanged is not DateTime changed)
        {
            return null;
        }

        return new DateTimeOffset(changed.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(changed, DateTimeKind.Utc) : changed.ToUniversalTime());
    }

    /// <summary>
    /// Feeds every radiator valve to the valve-health monitor once per pass, after the valves have moved: whether the
    /// app has it open, its own reading, and whether the boiler is on (relay mode only; on the boiler thermostat the app
    /// cannot know, and the monitor goes by other radiators warming instead).
    /// </summary>
    private void ObserveValveHealth(RoomSchedules schedules)
    {
        if (_valveHealth == null)
        {
            return;
        }

        bool? boilerBelievedOn = _lastSeenBoilerControlPath == BoilerControlPath.Relay ? _boilerOn : null;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (RoomSchedule room in schedules.Rooms)
        {
            double? roomTemperature = GetCurrentTemperatureForRoom(room);
            foreach (ICustomClimateControlEntity valve in GetSwitchesForRoom(room).OfType<ICustomClimateControlEntity>())
            {
                if (seen.Add(valve.EntityId))
                {
                    _valveHealth.Observe(
                        valve.EntityId,
                        new ValveObservation(IsValveOpenAfterPass(valve), valve.CurrentTemperature, valve.TargetTemperature, roomTemperature),
                        boilerBelievedOn,
                        now);
                }
            }
        }
    }

    /// <summary>Publishes what the valve-health monitor has seen of a radiator valve, for the Devices list.</summary>
    private void AttachValveHealth(RoomDeviceDto valveDevice)
    {
        if (_valveHealth == null)
        {
            return;
        }

        valveDevice.ValveHealth = [.. _valveHealth.RecordsFor(valveDevice.EntityId)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ValveHealthIssueDto
            {
                Kind = pair.Key,
                Flagged = pair.Value.Flagged,
                Count = pair.Value.Count,
                LastSeenAt = pair.Value.LastSeenAt?.ToString("O"),
                LastSeenDetail = pair.Value.LastSeenDetail,
                FromTemperature = pair.Value.FromTemperature,
                ToTemperature = pair.Value.ToTemperature,
                Minutes = pair.Value.Minutes,
                LastOkAt = pair.Value.LastOkAt?.ToString("O")
            })];
    }

    /// <summary>A valve is open when its setpoint is at least <see cref="ValveOpenMargin"/> above its own reading, where a TRV reliably heats.</summary>
    private static bool IsValveOpen(ICustomClimateControlEntity valve) => valve.TargetTemperature >= valve.CurrentTemperature + ValveOpenMargin;

    /// <summary>A valve is shut when its setpoint is below its own reading, where a TRV never heats. Between the two it is neither.</summary>
    private static bool IsValveShut(ICustomClimateControlEntity valve) => valve.TargetTemperature < valve.CurrentTemperature;

    /// <summary>
    /// Whether the valve health monitor should treat a valve as open once this pass's commands have landed: what it was
    /// sent, else not shut (its setpoint at or above its own reading), as the monitor was tuned on.
    /// </summary>
    private bool IsValveOpenAfterPass(ICustomClimateControlEntity valve) =>
        _valvesCommandedThisPass.TryGetValue(valve.EntityId, out bool sentOpen) ? sentOpen : !IsValveShut(valve);

    /// <summary>
    /// Whether a towel rail is known to be hot: the app runs the boiler and has it on. On the boiler thermostat
    /// nobody can tell, so it is not claimed.
    /// </summary>
    private bool IsTowelRailHot() => _lastSeenBoilerControlPath == BoilerControlPath.Relay && _boilerOn;

    /// <summary>
    /// Which control path the boiler is wired to, according to device settings. Nothing in Home
    /// Assistant can read the physical switch at the boiler, so this is configuration, not a
    /// reading, and anything unset means "leave the boiler alone".
    /// </summary>
    private async Task<BoilerControlPath> GetBoilerControlPathAsync()
    {
        try
        {
            DeviceSettingsDto? settings = await _deviceSettings.GetSettingsAsync();
            return settings?.Heating?.BoilerControlPath ?? BoilerControlPath.BoilerThermostat;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading the boiler control path from device settings - leaving the boiler alone");
            return BoilerControlPath.BoilerThermostat;
        }
    }

    /// <summary>
    /// Loads the per-device rules and each zone's presence detectors, and works out presence, once per evaluation
    /// pass. Saved settings (device settings <c>heating.deviceRules</c> and <c>heating.zoneOccupancy</c>) win; if
    /// none have ever been saved, or the settings cannot be read, the built-in defaults apply.
    /// </summary>
    private async Task PrepareDeviceRulesAsync()
    {
        Dictionary<string, DeviceRulesDto>? saved = null;
        Dictionary<string, List<string>>? zoneOccupancy = null;
        try
        {
            DeviceSettingsDto? settings = await _deviceSettings.GetSettingsAsync();
            saved = settings?.Heating?.DeviceRules;
            zoneOccupancy = settings?.Heating?.ZoneOccupancy;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read device rules from device settings - using the built-in defaults");
        }

        _deviceRulesAreDefault = saved == null;
        _deviceRules = saved != null
            ? new Dictionary<string, DeviceRulesDto>(saved, StringComparer.OrdinalIgnoreCase)
            : DefaultDeviceRules.For(_namedEntities);

        _presenceService.UseZoneOccupancy(zoneOccupancy);
        _presenceInUse = await GetPresenceInUseAsync();
    }

    /// <summary>
    /// Each presence zone's in-use state, plus <see cref="PresenceSources.House"/> = someone is home (any detector
    /// that shows someone is there). Motion sensors are deliberately not presence detectors. If presence cannot be
    /// worked out at all, nothing counts as in use.
    /// </summary>
    private async Task<Dictionary<string, bool>> GetPresenceInUseAsync()
    {
        Dictionary<string, bool> inUse = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            _presence = await _presenceService.GetSnapshotAsync();
            foreach ((string zone, bool zoneInUse) in _presence.Zones)
            {
                inUse[zone] = zoneInUse;
            }

            inUse[PresenceSources.House] = _presence.SomeoneHome;

            // A rule can also name a single detector, which is how a phone is chosen (owner, 2026-11-01). Detector ids
            // are hyphenated and zone names are not, so the two cannot collide; a zone keeps its name if they ever do.
            foreach ((string detectorId, bool detectorActive) in _presence.Detectors)
            {
                inUse.TryAdd(detectorId, detectorActive);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check presence - treating every zone as not in use");
            _presence = null;
        }

        return inUse;
    }

    /// <summary>The house's replaceable batteries, or null when there is no overview or it cannot be read.</summary>
    private List<BatteryDeviceDto>? ReadBatteries()
    {
        if (_batteryOverview == null)
        {
            return null;
        }

        try
        {
            return _batteryOverview.Read();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the house's batteries; room states go up without them");
            return null;
        }
    }

    /// <summary>A comparable summary of the batteries: what the UI shows of each, nothing else.</summary>
    private static string DescribeBatteries(List<BatteryDeviceDto>? batteries) =>
        batteries == null
            ? string.Empty
            : string.Join("\n", batteries.Select(battery =>
                $"{battery.EntityId}|{battery.Percent}|{battery.Area}|{battery.Name}|{string.Join(",", battery.DeviceEntityIds)}"));

    /// <summary>
    /// What the app has the boiler doing, for the UI. Only meaningful in relay mode. <c>BelievedOn</c> keeps its name from
    /// the fingerbot, when it was a belief; it is now the state the relay is kept in.
    /// </summary>
    private BoilerStateDto DescribeBoiler()
    {
        bool appControls = _lastSeenBoilerControlPath == BoilerControlPath.Relay;
        return new BoilerStateDto
        {
            AppControlsBoiler = appControls,
            BelievedOn = appControls && _boilerOn,
            Since = appControls ? _boilerOnSince?.ToString("O") : null,
            RelayAvailable = appControls ? ReadRelayState() != null : null
        };
    }

    /// <summary>The zone's presence detectors for the UI: those that count for it, and every one there is.</summary>
    private RoomOccupancyDto DescribeOccupancy(RoomSchedule room)
    {
        return new RoomOccupancyDto
        {
            DetectorIds = [.. _presenceService.DetectorsFor(room.Name)],
            IsDefault = _presenceService.ZoneOccupancyIsDefault,
            Available = [.. _presenceService.Detectors.Select(detector => new PresenceDetectorDto
            {
                Id = detector.Id,
                Label = detector.Label,
                MeansSomeoneHome = detector.MeansSomeoneHome,
                IsPhone = detector.IsPhone,
                Active = _presence?.Detectors.TryGetValue(detector.Id, out bool active) == true && active
            })]
        };
    }

    private DeviceRulesDto? GetRulesFor(string entityId)
    {
        return _deviceRules != null && _deviceRules.TryGetValue(entityId, out DeviceRulesDto? rules) ? rules : null;
    }

    /// <summary>Whether a drivable device's rules let it run right now. Devices without rules always may.</summary>
    private bool IsDeviceAllowed(object device)
    {
        string? entityId = device switch
        {
            ICustomSwitchEntity plug => plug.EntityId,
            ICustomClimateControlEntity valve => valve.EntityId,
            _ => null
        };

        if (entityId == null)
        {
            return true;
        }

        return DeviceRulesEvaluator.Allows(
            GetRulesFor(entityId),
            _timeProvider.GetLocalNow().DateTime,
            source => _presenceInUse.TryGetValue(source.Trim(), out bool inUse) && inUse);
    }

    /// <summary>A radiator valve left where it is because, in relay mode, the boiler is off.</summary>
    private bool IsWaitingForBoiler(object device) => _valvesWaitForBoiler && device is ICustomClimateControlEntity;

    private static string DeviceName(object device) => device switch
    {
        ICustomSwitchEntity plug => plug.EntityId,
        ICustomClimateControlEntity valve => valve.EntityId,
        _ => "unknown device"
    };
}