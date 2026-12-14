using HomeAssistant.Devices.Batteries;

namespace HomeAssistant.Services.Energy;

/// <param name="Tripped">The guard has just decided the export is not reaching the grid (once per export run).</param>
/// <param name="Blocked">Auto exports are blocked now (a trip's hold-off has not ended).</param>
/// <param name="CheckAgainIn">When another pass is needed although nothing else will wake the controller; null when none.</param>
/// <param name="ExportW">The grid export read when it tripped (the last trip's, while blocked).</param>
/// <param name="LoadW">The house load read when it tripped.</param>
/// <param name="BaselineW">The house load just before the export began.</param>
/// <param name="SentW">What the export should have sent to the grid.</param>
/// <param name="TrippedAt">When the last trip was.</param>
/// <param name="BlockedUntil">When the hold-off ends; null when not blocked.</param>
public sealed record ExportDiversionVerdict(bool Tripped, bool Blocked, TimeSpan? CheckAgainIn, double? ExportW, double? LoadW, double? BaselineW,
    double? SentW, DateTimeOffset? TrippedAt, DateTimeOffset? BlockedUntil);

/// <summary>
/// Notices a forced battery export that does not reach the grid (2026-12-14) and holds Auto exports off for a while. On that day a Hypervolt
/// in Super Eco, plugged in, read the battery's export as surplus and charged the car from it: at 16:17:30 the grid meter showed 3687 W
/// going out, by 16:20 the house load had gone from about 450 W to 7460 W and the export had fallen to 545 W, and for the next hour
/// (16:20-16:40 and 17:00-17:20, with a pause between) the load stayed at 7.2-7.5 kW and the export at 0.4-0.8 kW. 7 kWh left the battery (85% to 39%) for
/// a planned 2.4 kWh export, and the house imported 1.7 kWh at 35.6p that evening. <see cref="CarSurplusMode"/> is the first line of defence
/// and failed that day (its inputs read null from a quiet charger); this is the second, and does not care what is following the surplus, or why.
/// <para>
/// A forced export is <b>diverted</b> when it has been in force for <see cref="JudgeAfter"/> (the inverter and the car take a few seconds to
/// settle: the Hypervolt took 8-43 s to start charging, gotcha 59), the grid export is under <see cref="GridShareBelow"/> of what was being
/// sent, and the house load is at least <see cref="LoadRiseW"/> above what it was just before the export began, for <see cref="ConfirmFor"/>
/// (one reading is not enough). Anything unknown is "do not judge": no live reading, no known baseline, or no known limit never stops an export.
/// </para>
/// <para>
/// A trip blocks Auto exports for <see cref="HoldOff"/>, doubling (up to <see cref="MaxHoldOff"/>) for each further trip within
/// <see cref="Memory"/>. Whether the export itself is stopped is the controller's decision: only an Auto export is. A manual export zone, the
/// owner's discharge boost and a VPP export event keep exporting, and the controller logs and records that it saw the diversion. The guard
/// trips at most once per run of exporting, so an export that carries on does not warn every minute.
/// </para>
/// </summary>
public sealed class ExportDiversionGuard
{
    /// <summary>The export must have been in force this long before it is judged.</summary>
    public static readonly TimeSpan JudgeAfter = TimeSpan.FromSeconds(60);

    /// <summary>The grid export is "not reaching the grid" when it is under this fraction of what was sent.</summary>
    public const double GridShareBelow = 0.5;

    /// <summary>And the house load is this much above what it was just before the export began (the car on 2026-12-14 added about 7 kW).</summary>
    public const double LoadRiseW = 2000;

    /// <summary>Both must hold for this long before the guard trips, so a reading that moves for a moment is not a diversion.</summary>
    public static readonly TimeSpan ConfirmFor = TimeSpan.FromSeconds(15);

    /// <summary>How often to look while a forced export is in force: nothing wakes the controller when a car starts charging from it.</summary>
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(30);

    /// <summary>The sample "just before" must be no older than this when the export begins, or the baseline is unknown.</summary>
    public static readonly TimeSpan BaselineMaxAge = TimeSpan.FromMinutes(15);

    /// <summary>Auto exports are blocked this long after the first trip.</summary>
    public static readonly TimeSpan HoldOff = TimeSpan.FromMinutes(60);

    /// <summary>The hold-off doubles for each trip within <see cref="Memory"/> of the one before, up to this.</summary>
    public static readonly TimeSpan MaxHoldOff = TimeSpan.FromHours(4);

    /// <summary>A trip this long after the last starts again at <see cref="HoldOff"/>.</summary>
    public static readonly TimeSpan Memory = TimeSpan.FromHours(12);

    /// <summary>A limit under this is not a number to judge by (a reading of 0 means unknown; the owner's is 3680 W).</summary>
    public const double MinSentW = 1000;

    private readonly object _lock = new();
    private double? _loadBeforeW;
    private DateTimeOffset _loadBeforeAt;
    private DateTimeOffset? _exportSince;
    private double? _baselineW;
    private DateTimeOffset? _suspectSince;
    private bool _trippedThisRun;
    private int _trips;
    private DateTimeOffset? _trippedAt;
    private DateTimeOffset? _blockedUntil;
    private double? _tripExportW;
    private double? _tripLoadW;
    private double? _tripBaselineW;
    private double? _tripSentW;

    /// <summary>True while Auto exports are held off.</summary>
    public bool IsBlocked(DateTimeOffset now)
    {
        lock (_lock)
        {
            return _blockedUntil is { } until && now < until;
        }
    }

    /// <param name="now">The time now.</param>
    /// <param name="forcedExport">The battery is being force-discharged to the grid right now (the inverter's mode, or a trimmed export by remote control).</param>
    /// <param name="sentW">What that export sends: the trimmed power, else the inverter's export limit. Null or under <see cref="MinSentW"/>: not judged.</param>
    /// <param name="live">The inverter's live power; null when unreadable.</param>
    public ExportDiversionVerdict Observe(DateTimeOffset now, bool forcedExport, double? sentW, LivePowerReading? live)
    {
        lock (_lock)
        {
            double? load = FeedInGate.HouseLoadW(live);
            bool tripped = false;
            TimeSpan? again = null;

            if (!forcedExport)
            {
                // What the house draws while nothing is being exported is the baseline for the next export.
                _exportSince = null;
                _suspectSince = null;
                _trippedThisRun = false;
                if (load.HasValue)
                {
                    _loadBeforeW = load;
                    _loadBeforeAt = now;
                }
            }
            else
            {
                if (_exportSince == null)
                {
                    _exportSince = now;
                    _suspectSince = null;
                    _baselineW = _loadBeforeW.HasValue && now - _loadBeforeAt <= BaselineMaxAge ? _loadBeforeW : null;
                }

                if (!_trippedThisRun)
                {
                    TimeSpan inForce = now - _exportSince.Value;
                    if (inForce < JudgeAfter)
                    {
                        again = JudgeAfter - inForce + TimeSpan.FromSeconds(1);
                    }
                    else
                    {
                        again = Recheck;
                        double? exportW = live?.GridExportW;
                        bool judgeable = sentW is >= MinSentW && exportW.HasValue && load.HasValue && _baselineW.HasValue;
                        bool diverted = judgeable && exportW!.Value < sentW!.Value * GridShareBelow && load!.Value >= _baselineW!.Value + LoadRiseW;
                        if (!diverted)
                        {
                            _suspectSince = null;
                        }
                        else
                        {
                            _suspectSince ??= now;
                            if (now - _suspectSince.Value >= ConfirmFor)
                            {
                                tripped = true;
                                _trippedThisRun = true;
                                _trips = _trippedAt is { } last && now - last <= Memory ? _trips + 1 : 1;
                                _trippedAt = now;
                                TimeSpan hold = TimeSpan.FromTicks(Math.Min(HoldOff.Ticks * (1L << Math.Min(_trips - 1, 10)), MaxHoldOff.Ticks));
                                _blockedUntil = now + hold;
                                (_tripExportW, _tripLoadW, _tripBaselineW, _tripSentW) = (exportW, load, _baselineW, sentW);
                                again = null;
                            }
                            else
                            {
                                again = ConfirmFor - (now - _suspectSince.Value) + TimeSpan.FromSeconds(1);
                            }
                        }
                    }
                }
            }

            bool blocked = _blockedUntil is { } until && now < until;
            if (blocked)
            {
                // A pass when the hold-off ends, so the plan is told exports are allowed again.
                TimeSpan untilEnd = _blockedUntil!.Value - now + TimeSpan.FromSeconds(1);
                again = again == null || untilEnd < again ? untilEnd : again;
            }

            return new ExportDiversionVerdict(tripped, blocked, again, _tripExportW, _tripLoadW, _tripBaselineW, _tripSentW, _trippedAt,
                blocked ? _blockedUntil : null);
        }
    }
}
