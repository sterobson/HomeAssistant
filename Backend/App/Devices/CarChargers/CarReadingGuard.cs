namespace HomeAssistant.Devices.CarChargers;

/// <summary>What happened to the charger's credibility on this look, for the log: any of these, once.</summary>
[Flags]
internal enum CarReadingEvent
{
    None = 0,

    /// <summary>The charger's sensors stopped reporting for longer than <see cref="CarReadingGuard.StaleAfter"/>.</summary>
    WentStale = 1,

    /// <summary>They are reporting again.</summary>
    ReportingAgain = 2,

    /// <summary>The charger claims a big draw that the meter does not show.</summary>
    ContradictedByMeter = 4,

    /// <summary>The meter shows a draw that fits the charger's claim again.</summary>
    MeterAgreesAgain = 8,
}

/// <param name="Believed">The charger's reading counts: feed it to the damper. False means treat the car as not charging.</param>
/// <param name="Amps">The charger's current when it is believed, else null.</param>
/// <param name="Note">When the reading is stale or contradicted: a sentence for the decision record and the log (also while a stale reading is still believed). Else null.</param>
/// <param name="CheckAgainIn">When another pass is needed although the charger will send nothing (its silence or the meter's disagreement has to be waited out); null when not.</param>
internal sealed record CarReading(bool Believed, double? Amps, string? Note, CarReadingEvent Event, TimeSpan? CheckAgainIn, double ClaimedWatts, double? LoadWatts,
    DateTimeOffset? LastReportedAt);

/// <summary>
/// Decides whether the car charger's current can be believed (2026-12-06). On that day the Hypervolt lost its cloud link at 13:13 (Home
/// Assistant's log: "sync.apply failed: Device is offline", 149 times) while its integration stayed <c>loaded</c>, and every entity kept its
/// last value, with no report at all, until the integration was reloaded at 16:57: 27.7 A looked like a charging car for 3 h 44 min. The
/// car really did charge until 16:00 (Octopus's dispatch; the meter drew 6.6 to 8.6 kW), then stopped, and the controller went on holding the
/// battery for the hour after, while the house imported at 35.6p with the battery full.
/// <para>
/// Two checks, both from the recorder's 10 days (<c>tools/ha</c>, 2026-12-06):
/// </para>
/// <list type="bullet">
/// <item><b>Freshness.</b> The newest report among the charger's grid, house, CT and EV power sensors and its current. Their gaps have a
/// median under 2 s and a 99.9th percentile of 12 s, and the only gaps over 3 minutes in 10 days were a 3.1-minute stutter just before the
/// 13:13 failure and the charger's real outages (47, 13, 53, 13, 176, 51, 232 and 224 minutes; the shortest of those 12.6 min). <see cref="StaleAfter"/> is 5 minutes.</item>
/// <item><b>The meter.</b> The car is behind the inverter's meter, so while it charges the house load the inverter computes (solar + import
/// - export - battery charge: <c>FeedInGate.HouseLoadW</c>) is at least what the charger claims: over 794 minutes of charging with a claim of
/// 2 kW or more the load was 1.01 times the claim at the 1st percentile (median 1.07). A claim the load stays under a third of
/// for <see cref="ContradictedFor"/> is not a car charging. The only such stretches outside the frozen afternoon were 10 to 20 seconds at
/// the start or end of a session.</item>
/// </list>
/// <para>
/// A stale reading is not simply "not charging": the car charged for 2 h 47 min after the link died, and releasing the battery then
/// would have fed it 6.6 kW from the battery. So while the reading is stale the last claim stands only as long as the meter still shows a
/// load that fits it, and with no meter reading, or a claim under 2 kW that the meter cannot confirm, it does not. The meter is trusted
/// only once this run of the app has seen it agree with the charger (<see cref="SeenFor"/>), so a house whose car is not behind the meter
/// is never judged by it.
/// </para>
/// </summary>
internal sealed class CarReadingGuard
{
    /// <summary>How long the charger's sensors may stay silent before the reading is old.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    /// <summary>The charger's mains voltage, as the planner uses it (the Hypervolt reads 229 to 231 V): current × this is the draw it claims.</summary>
    public const double Volts = 230;

    /// <summary>A claim below this (about 8.7 A) is too small for the meter to confirm or deny: house load moves by that much on its own.</summary>
    public const double MinClaimWatts = 2000;

    /// <summary>The meter contradicts a claim when the house load is under this fraction of it.</summary>
    public const double ContradictedBelowFraction = 1.0 / 3;

    /// <summary>It must do so for this long (the longest false stretch in 10 days was 20 s).</summary>
    public static readonly TimeSpan ContradictedFor = TimeSpan.FromMinutes(2);

    /// <summary>The meter "agrees" with the charger when the load is at least this fraction of the claim (the 1st percentile was 1.01).</summary>
    public const double AgreesAtFraction = 0.9;

    /// <summary>It must agree for this long, once, before the meter is trusted to contradict the charger.</summary>
    public static readonly TimeSpan SeenFor = TimeSpan.FromSeconds(30);

    /// <summary>While a big claim is being watched, how often to look again.</summary>
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(30);

    private readonly object _lock = new();
    private bool _stale;

    /// <summary>The meter has been seen to disagree with the charger's claim and has not agreed since: the reading stays ignored (see <see cref="Observe"/>).</summary>
    private bool _ignoring;
    private bool _meterSeesCar;
    private DateTimeOffset? _agreeSince;
    private DateTimeOffset? _lowSince;

    /// <summary>True when the newest report is older than <see cref="StaleAfter"/>. Unknown (null) is not stale.</summary>
    public static bool IsStale(DateTimeOffset now, DateTimeOffset? lastReportedAt) => lastReportedAt is { } at && now - at > StaleAfter;

    /// <summary>
    /// Looks at the charger's reading. <b>Disbelief is sticky</b>: once the meter has contradicted the claim, the reading stays ignored until
    /// the meter agrees with it again (the load back at <see cref="AgreesAtFraction"/> of the claim for <see cref="SeenFor"/>) or the claim
    /// falls under <see cref="MinClaimWatts"/> from a charger that is reporting. A load that merely climbs back over a third of the claim does not
    /// restore it: at 16:20 on 2026-12-06 an oven took the house to 2.5 kW against a frozen claim of 6.4 kW, which a "no longer under a
    /// third" rule would have read as the car again, holding the battery while the oven was bought at 35.6p.
    /// </summary>
    /// <param name="now">The time now.</param>
    /// <param name="amps">The charger's current as Home Assistant holds it (a frozen value when the charger has gone quiet).</param>
    /// <param name="lastReportedAt">The newest report from the charger's fast-changing sensors; null when unknown (the reading is then taken as fresh).</param>
    /// <param name="loadWatts">The house load from the inverter's live power; null when it cannot be worked out.</param>
    /// <param name="reportedSince">Formats the time of the last report for the note (local time).</param>
    public CarReading Observe(DateTimeOffset now, double? amps, DateTimeOffset? lastReportedAt, double? loadWatts, Func<DateTimeOffset, string>? reportedSince = null)
    {
        lock (_lock)
        {
            CarReadingEvent events = CarReadingEvent.None;
            bool stale = IsStale(now, lastReportedAt);
            if (stale != _stale)
            {
                events |= stale ? CarReadingEvent.WentStale : CarReadingEvent.ReportingAgain;
                _stale = stale;
            }

            double claimed = amps > CarChargeDamper.ThresholdAmps ? amps.Value * Volts : 0;
            bool big = claimed >= MinClaimWatts;

            // How long the load has covered the claim (90% of it): what the meter must show to see the car, and to see it again.
            bool agreeing = big && loadWatts is { } seen && seen >= claimed * AgreesAtFraction;
            if (agreeing)
            {
                _agreeSince ??= now;
            }
            else
            {
                _agreeSince = null;
            }

            bool agreedLongEnough = _agreeSince is { } since0 && now - since0 >= SeenFor;

            // Learn that the meter sees this car, from a fresh claim only (a frozen one proves nothing). Kept for the life of the app.
            if (!stale && agreedLongEnough)
            {
                _meterSeesCar = true;
            }

            bool low = big && _meterSeesCar && loadWatts is { } load && load < claimed * ContradictedBelowFraction;
            if (low)
            {
                _lowSince ??= now;
            }
            else
            {
                _lowSince = null;
            }

            bool contradicted = low && now - _lowSince!.Value >= ContradictedFor;
            bool meterLost = stale && big && _meterSeesCar && loadWatts == null;
            if (contradicted || meterLost)
            {
                if (!_ignoring && contradicted)
                {
                    events |= CarReadingEvent.ContradictedByMeter;
                }

                _ignoring = true;
            }
            else if (_ignoring && (agreedLongEnough || (!stale && !big)))
            {
                _ignoring = false;
                events |= CarReadingEvent.MeterAgreesAgain;
            }

            bool believed = !_ignoring;
            string? note = null;
            if (stale)
            {
                string since = reportedSince != null && lastReportedAt.HasValue ? reportedSince(lastReportedAt.Value) : "a while ago";

                // The claim is old: it stands only while the meter is known to see the car, still reads, and has not contradicted it.
                believed = big && _meterSeesCar && !_ignoring;
                note = believed
                    ? $"the car charger has not reported since {since}, but the meter does not contradict its last reading"
                    : $"the car charger has not reported since {since}, so its reading is ignored";
            }
            else if (_ignoring)
            {
                note = $"the car charger says {claimed:F0} W but the meter shows {(loadWatts.HasValue ? loadWatts.Value.ToString("F0") : "nothing readable")} W, so its reading is ignored";
            }

            TimeSpan? again = null;
            if (lastReportedAt is { } last && !stale)
            {
                // Nothing wakes the controller when a charger goes quiet.
                again = last + StaleAfter + TimeSpan.FromSeconds(1) - now;
                if (again < TimeSpan.FromSeconds(1))
                {
                    again = TimeSpan.FromSeconds(1);
                }
            }

            if (big && (believed || _ignoring))
            {
                // A steady current sends no change, and the meter's disagreement (or its agreement again) is only seen by looking.
                TimeSpan watch = Recheck;
                if (believed && _lowSince is { } lowSince)
                {
                    TimeSpan left = ContradictedFor - (now - lowSince) + TimeSpan.FromSeconds(1);
                    if (left > TimeSpan.Zero && left < watch)
                    {
                        watch = left;
                    }
                }

                again = again == null || watch < again ? watch : again;
            }

            return new CarReading(believed, believed ? amps : null, note, events, again, claimed, loadWatts, lastReportedAt);
        }
    }
}
