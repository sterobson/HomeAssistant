namespace HomeAssistant.Devices.CarChargers;

/// <summary>
/// Turns the charger's raw "drawing current" reading into a steady "the car is charging" (2026-12-04). On 2026-12-04 the Hypervolt in
/// Super Eco started the car for 3 to 10 seconds at a time, each start stopped the battery and each stop let it export again, so the
/// inverter was switched several times a minute. The car counts as charging only once the reading has been above the threshold, unbroken,
/// for <see cref="OnAfter"/>, and stops counting only once it has been at or below it, unbroken, for <see cref="OffAfter"/>: a blip in
/// either direction is bridged. The same shape as <see cref="HomeAssistant.Services.LatchedCondition"/>, but it also says how long until
/// the answer would change, so the controller can schedule a pass for that moment (a steady reading sends no further change to wake it).
/// <para>
/// The first reading is taken as it is, with no delay: an app that starts while the car is charging must not feed it for ten seconds, and
/// one that starts with it idle has nothing to wait for. From then on a change has to last.
/// </para>
/// </summary>
internal sealed class CarChargeDamper
{
    /// <summary>The current above which the car is drawing, in amps (as before damping).</summary>
    public const double ThresholdAmps = 1;

    /// <summary>How long the reading must stay above the threshold before the car counts as charging.</summary>
    public static readonly TimeSpan OnAfter = TimeSpan.FromSeconds(10);

    /// <summary>How long it must stay at or below before the car counts as no longer charging.</summary>
    public static readonly TimeSpan OffAfter = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    private bool _started;
    private bool _raw;
    private bool _steady;
    private DateTimeOffset _rawSince;

    public CarChargeDamper(TimeProvider clock)
    {
        _clock = clock;
    }

    /// <summary>Notes the current reading and returns whether the car counts as charging. An unreadable current (null) is not drawing.</summary>
    public bool Observe(double? currentAmps)
    {
        bool raw = currentAmps > ThresholdAmps;
        lock (_lock)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            if (!_started)
            {
                _started = true;
                _raw = raw;
                _steady = raw;
                _rawSince = now;
                return _steady;
            }

            // A change of reading restarts the count: a blip never builds up towards a switch.
            if (raw != _raw)
            {
                _raw = raw;
                _rawSince = now;
            }

            if (_raw != _steady && now - _rawSince >= (_raw ? OnAfter : OffAfter))
            {
                _steady = _raw;
            }

            return _steady;
        }
    }

    /// <summary>
    /// The charger's reading cannot be believed (<see cref="CarReadingGuard"/>): the car does not count as charging at once, without the
    /// 30 s wait, which is for a reading that dips, not for one that is known to be wrong. A reading that comes back above the threshold
    /// then has to last <see cref="OnAfter"/> like any other start.
    /// </summary>
    public bool Distrust()
    {
        lock (_lock)
        {
            _started = true;
            _raw = false;
            _steady = false;
            _rawSince = _clock.GetUtcNow();
            return false;
        }
    }

    /// <summary>How long until the answer changes if the reading stays as it is, or null when it is not about to.</summary>
    public TimeSpan? ChangesIn
    {
        get
        {
            lock (_lock)
            {
                if (!_started || _raw == _steady)
                {
                    return null;
                }

                TimeSpan left = (_raw ? OnAfter : OffAfter) - (_clock.GetUtcNow() - _rawSince);
                return left < TimeSpan.Zero ? TimeSpan.Zero : left;
            }
        }
    }
}
