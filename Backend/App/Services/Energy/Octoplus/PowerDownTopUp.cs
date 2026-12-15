using HomeAssistant.Devices.Batteries;
using System.Globalization;
using System.Linq;

namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>
/// The Power Down top-up export's rules (owner, 2026-12-15). A Power Down half hour earns a Happy Hour token when the home's net grid
/// import (import less export) is below Octopus's baseline for it. Measured on the owner's house on 2026-12-15, the inverter in self-use
/// leaks 10 to 16 Wh of import in a half hour and the baseline is that same leak, so self-use alone is a coin flip. Exporting 0.05 to 0.1
/// kWh in each half hour beats it clearly, so the app force-discharges for a minute or so early in each half hour of a joined session.
/// Pure, so each rule is a test.
/// </summary>
public static class PowerDownTopUpRules
{
    /// <summary>How far under the baseline the half hour should end, in kWh.</summary>
    public const double MarginKwh = 0.05;

    /// <summary>The import the rest of the half hour is assumed to add at the least, in watts, however quiet the half hour has been.</summary>
    public const double MinAllowanceW = 50;

    /// <summary>A burst does not start until this far into the half hour: the car pause has been confirmed and the half hour's start measured.</summary>
    public static readonly TimeSpan StartAfter = TimeSpan.FromSeconds(90);

    /// <summary>No burst starts in the last stretch of the half hour: the inverter's mode switch takes seconds and there would be no time to export.</summary>
    public static readonly TimeSpan NoStartInLast = TimeSpan.FromSeconds(60);

    /// <summary>A burst lasts at least this long once started, so the inverter's mode is not switched back and forth.</summary>
    public static readonly TimeSpan MinBurst = TimeSpan.FromSeconds(30);

    /// <summary>A burst never lasts longer than this. An export that is not getting anywhere in this time is going somewhere other than the grid.</summary>
    public static readonly TimeSpan MaxBurst = TimeSpan.FromMinutes(3);

    /// <summary>The time between one burst ending and the next starting.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(2);

    public const int MaxBurstsPerHalfHour = 3;

    /// <summary>
    /// More than this to export means the house is importing far more than a top-up can undo (an oven, a kettle, the car): no burst starts, since
    /// a few hundred Wh would not bring the half hour under the baseline anyway.
    /// </summary>
    public const double MaxNeededKwh = 0.4;

    /// <summary>How often the grid readings are sampled, and a burst's progress looked at, while a session half hour runs.</summary>
    public static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(15);

    /// <summary>Readings further apart than this are not integrated across: nothing is known of the gap.</summary>
    public static readonly TimeSpan MaxSampleGap = TimeSpan.FromSeconds(90);

    /// <summary>The settle margin by which the battery is kept off its floors: no top-up within this many percent of the floor or of Never below.</summary>
    public const double FloorMarginPercent = 2;

    public static DateTimeOffset HalfHourStart(DateTimeOffset at)
    {
        DateTimeOffset utc = at.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute < 30 ? 0 : 30, 0, TimeSpan.Zero);
    }

    /// <summary>What the rest of the half hour is allowed to add to the net: the time left at the larger of <see cref="MinAllowanceW"/> and the import seen in self-use.</summary>
    public static double AllowanceKwh(TimeSpan remaining, double importRateW) =>
        Math.Max(0, remaining.TotalHours) * Math.Max(MinAllowanceW, importRateW) / 1000.0;

    /// <summary>The net so far at or under which the burst is done: the baseline less the margin, less the allowance.</summary>
    public static double StopAtNetKwh(double baselineNetKwh, TimeSpan remaining, double importRateW) =>
        baselineNetKwh - MarginKwh - AllowanceKwh(remaining, importRateW);

    /// <summary>How much more has to be exported to be done: positive means a burst is wanted.</summary>
    public static double NeededKwh(double netSoFarKwh, double baselineNetKwh, TimeSpan remaining, double importRateW) =>
        netSoFarKwh - StopAtNetKwh(baselineNetKwh, remaining, importRateW);
}

/// <summary>What the controller knows when it asks the tracker for this pass.</summary>
/// <param name="SessionCovers">A joined Power Down covers this half hour and no VPP export event touches it, and the top-up is switched on.</param>
/// <param name="Blocker">A reason this pass must not export, or null. The reason ends any burst in progress.</param>
/// <param name="OtherExport">Something else already exports (the plan, a zone, a trimmed export): no burst of ours is needed, and none in progress is ours.</param>
public sealed record TopUpInput(DateTimeOffset Now, bool SessionCovers, double BaselineNetKwh, bool BaselineKnown, double ExportLimitW,
    string? Blocker, bool OtherExport);

/// <param name="Export">Force-discharge this pass.</param>
/// <param name="Reason">What to say about it: why a burst is on, or why it is not wanted (null: nothing to say).</param>
/// <param name="CheckAgainIn">When to look again; null once nothing more is wanted of this half hour or of the session.</param>
/// <param name="Started">A burst began this pass (one Information line each).</param>
/// <param name="Ended">A burst ended this pass.</param>
public sealed record TopUpStep(bool Export, string? Reason, TimeSpan? CheckAgainIn, bool Started = false, bool Ended = false, double NeededKwh = 0)
{
    public static TopUpStep Idle { get; } = new(false, null, null);
}

/// <summary>
/// Integrates the grid's live readings over each half hour and decides the bursts. The controller calls <see cref="Observe"/> and then
/// <see cref="Decide"/> on every pass, and passes come every <see cref="PowerDownTopUpRules.SampleEvery"/> while a session half hour runs. One instance
/// per controller, used under its pass lock.
/// </summary>
public sealed class PowerDownTopUpTracker
{
    private DateTimeOffset _half = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastAt;
    private LivePowerReading? _last;
    private double _netKwh;
    private double _importOutsideBurstKwh;
    private double _secondsOutsideBurst;
    private bool _bursting;
    private DateTimeOffset _burstStart;
    private double _burstNeededKwh;
    private int _bursts;
    private DateTimeOffset? _lastBurstEnd;

    /// <summary>The half hour's net grid import so far, in kWh, from the readings seen (a stretch with no reading counts as nothing).</summary>
    public double NetKwh => _netKwh;

    /// <summary>The import seen outside bursts, in watts: what the house draws from the grid in self-use. Zero until anything has been seen.</summary>
    public double SelfUseImportW => _secondsOutsideBurst < 1 ? 0 : _importOutsideBurstKwh * 3_600_000 / _secondsOutsideBurst;

    public bool Bursting => _bursting;

    public int Bursts => _bursts;

    private void Reset(DateTimeOffset half)
    {
        _half = half;
        _lastAt = null;
        _last = null;
        _netKwh = 0;
        _importOutsideBurstKwh = 0;
        _secondsOutsideBurst = 0;
        _bursting = false;
        _burstNeededKwh = 0;
        _bursts = 0;
        _lastBurstEnd = null;
    }

    /// <summary>Adds the time since the last reading to the half hour's net (trapezoid over the two readings), and starts a new half hour at the boundary.</summary>
    public void Observe(DateTimeOffset now, LivePowerReading? live)
    {
        DateTimeOffset half = PowerDownTopUpRules.HalfHourStart(now);
        if (half != _half)
        {
            Reset(half);
        }

        bool usable = live is { GridImportW: not null, GridExportW: not null };
        if (usable && _last != null && _lastAt is { } before && now > before && now - before <= PowerDownTopUpRules.MaxSampleGap)
        {
            double hours = (now - before).TotalHours;
            double importW = (_last.GridImportW!.Value + live!.GridImportW!.Value) / 2;
            double exportW = (_last.GridExportW!.Value + live.GridExportW!.Value) / 2;
            _netKwh += (importW - exportW) * hours / 1000.0;
            if (!_bursting)
            {
                _importOutsideBurstKwh += importW * hours / 1000.0;
                _secondsOutsideBurst += (now - before).TotalSeconds;
            }
        }

        _last = usable ? live : null;
        _lastAt = usable ? now : null;
    }

    public TopUpStep Decide(TopUpInput input)
    {
        DateTimeOffset now = input.Now;
        DateTimeOffset half = PowerDownTopUpRules.HalfHourStart(now);
        if (half != _half)
        {
            Reset(half);
        }

        TimeSpan elapsed = now - half;
        TimeSpan remaining = half.AddMinutes(30) - now;
        bool wasBursting = _bursting;

        if (!input.SessionCovers)
        {
            EndBurst(now);
            return new TopUpStep(false, null, null, Ended: wasBursting);
        }

        if (input.Blocker != null)
        {
            EndBurst(now);
            return new TopUpStep(false, input.Blocker, PowerDownTopUpRules.SampleEvery, Ended: wasBursting);
        }

        if (input.OtherExport)
        {
            EndBurst(now);
            return new TopUpStep(false, "The battery is already exporting", PowerDownTopUpRules.SampleEvery, Ended: wasBursting);
        }

        double needed = PowerDownTopUpRules.NeededKwh(_netKwh, input.BaselineNetKwh, remaining, SelfUseImportW);

        if (_bursting)
        {
            TimeSpan length = now - _burstStart;
            if (length >= PowerDownTopUpRules.MaxBurst || (length >= PowerDownTopUpRules.MinBurst && needed <= 0))
            {
                EndBurst(now);
                return new TopUpStep(false, length >= PowerDownTopUpRules.MaxBurst
                    ? "The top-up export ran for 3 minutes without getting the half hour under the baseline: stopped"
                    : "This half hour is under the baseline", PowerDownTopUpRules.SampleEvery, Ended: true);
            }

            double limitKw = (input.ExportLimitW > 0 ? input.ExportLimitW : 3680) / 1000.0;
            TimeSpan toGo = needed > 0 ? TimeSpan.FromHours(needed / limitKw) : PowerDownTopUpRules.MinBurst - length;
            TimeSpan next = Min(Max(toGo, TimeSpan.FromSeconds(5)), PowerDownTopUpRules.SampleEvery, remaining + TimeSpan.FromSeconds(1));
            return new TopUpStep(true, Describe(_burstNeededKwh, input), next);
        }

        TimeSpan sample = PowerDownTopUpRules.SampleEvery;
        if (_bursts >= PowerDownTopUpRules.MaxBurstsPerHalfHour)
        {
            return new TopUpStep(false, "The top-up has run three times in this half hour", sample);
        }

        if (elapsed < PowerDownTopUpRules.StartAfter)
        {
            return new TopUpStep(false, null, Min(sample, PowerDownTopUpRules.StartAfter - elapsed + TimeSpan.FromSeconds(1)));
        }

        if (remaining < PowerDownTopUpRules.NoStartInLast)
        {
            return new TopUpStep(false, null, remaining + TimeSpan.FromSeconds(1));
        }

        if (_lastBurstEnd is { } ended && now - ended < PowerDownTopUpRules.MinGap)
        {
            return new TopUpStep(false, null, Min(sample, PowerDownTopUpRules.MinGap - (now - ended) + TimeSpan.FromSeconds(1)));
        }

        if (needed <= 0)
        {
            return new TopUpStep(false, null, sample);
        }

        if (needed > PowerDownTopUpRules.MaxNeededKwh)
        {
            return new TopUpStep(false, $"The house is importing too much for a top-up to bring this half hour under the baseline ({needed:0.##} kWh would be needed)", sample);
        }

        _bursting = true;
        _burstStart = now;
        _burstNeededKwh = needed;
        _bursts++;
        return new TopUpStep(true, Describe(needed, input), Min(Max(TimeSpan.FromHours(needed / ((input.ExportLimitW > 0 ? input.ExportLimitW : 3680) / 1000.0)),
            TimeSpan.FromSeconds(5)), sample, remaining + TimeSpan.FromSeconds(1)), Started: true, NeededKwh: needed);
    }

    private void EndBurst(DateTimeOffset now)
    {
        if (_bursting)
        {
            _bursting = false;
            _lastBurstEnd = now;
        }
    }

    private static string Describe(double needed, TopUpInput input)
    {
        string baseline = input.BaselineKnown
            ? $"the baseline ({(input.BaselineNetKwh * 1000).ToString("0.#", CultureInfo.InvariantCulture)} Wh)"
            : "the baseline (not known, taken as 0)";
        return $"exporting {needed.ToString("0.0#", CultureInfo.InvariantCulture)} kWh so this half hour is below {baseline}";
    }

    private static TimeSpan Min(params TimeSpan[] values) => values.Min();

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
