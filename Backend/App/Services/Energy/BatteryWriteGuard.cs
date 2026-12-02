using HomeAssistant.Devices.Batteries;

namespace HomeAssistant.Services.Energy;

/// <summary>What <see cref="BatteryWriteGuard.Assess"/> says to do about the state the controller wants.</summary>
internal enum WriteVerdict
{
    /// <summary>Nothing stops the controller sending the command (or nothing needs sending).</summary>
    Send,

    /// <summary>A command was sent less than <see cref="BatteryWriteGuard.ReadBackAfter"/> ago: do not send again, and conclude nothing yet.</summary>
    WaitForReadBack,

    /// <summary>The inverter took a command and then reverted it: not sending the same one again until the back-off ends.</summary>
    BackedOff
}

/// <param name="Verdict">Whether to send.</param>
/// <param name="RevertedNow">This call found that a command had been reverted.</param>
/// <param name="WarnNow">The revert is the first of an outage, so it should be logged as a warning.</param>
/// <param name="HeldNow">This call found that a command held, ending an outage that had been reported.</param>
/// <param name="WakeAt">When the controller should look again if nothing else prompts it.</param>
internal sealed record WriteAssessment(WriteVerdict Verdict, bool RevertedNow, bool WarnNow, bool HeldNow, DateTimeOffset? WakeAt);

/// <summary>
/// Notices when the inverter ignores the battery's commands (2026-12-01: after a firmware update it came back
/// <c>Locked</c>, accepted every select write, showed it for about 13 s and then reverted it; the controller took each
/// revert as a state change and wrote again, 2,938 times overnight, and the battery never charged).
///
/// The controller asks <see cref="Assess"/> on every pass, with the state it wants and the one the inverter reads, and
/// <see cref="NoteSent"/> whenever it sends. A command is judged only once <see cref="ReadBackAfter"/> has passed: the
/// inverter shows the new state at first, so a read at +2 s proves nothing, and between a send and its read-back nothing
/// is sent again for the same state. A command that has not held is not sent again for a minute, then two, doubling to
/// <see cref="MaxBackOff"/>. The back-off ends as soon as a command holds or the state wanted changes; "outage" (for
/// warning once) ends only when a command holds. Pure: time is passed in, so tests drive it with a fake clock.
/// </summary>
internal sealed class BatteryWriteGuard
{
    /// <summary>How long after a command to read the inverter back. The revert was seen 13 to 16 s after each write.</summary>
    internal static readonly TimeSpan ReadBackAfter = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan InitialBackOff = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan MaxBackOff = TimeSpan.FromMinutes(10);

    private BatteryState? _pendingWanted;
    private DateTimeOffset _pendingSentAt;

    private BatteryState? _backOffWanted;
    private TimeSpan _backOff;
    private DateTimeOffset _backOffUntil;

    private bool _outage;

    /// <summary>The inverter has taken a command and then reverted it, and no command has held since.</summary>
    internal bool InOutage => _outage;

    /// <summary>How long the controller is currently holding back from sending the state that was reverted.</summary>
    internal TimeSpan CurrentBackOff => _backOff;

    /// <summary>The state the controller wanted when the outage was last confirmed.</summary>
    internal BatteryState? OutageWanted { get; private set; }

    /// <summary>The state the inverter read when the outage was last confirmed.</summary>
    internal BatteryState? OutageRead { get; private set; }

    /// <summary>When the outage began (the first revert was confirmed).</summary>
    internal DateTimeOffset? OutageSince { get; private set; }

    /// <summary>
    /// Ends the back-off (and any command awaiting its read-back) so the next pass may send at once, e.g. when the inverter
    /// has just been unlocked. The outage itself stays until a command holds.
    /// </summary>
    internal void EndBackOff()
    {
        _backOffWanted = null;
        _pendingWanted = null;
    }

    internal void NoteSent(BatteryState wanted, DateTimeOffset now)
    {
        _pendingWanted = wanted;
        _pendingSentAt = now;
    }

    internal WriteAssessment Assess(BatteryState wanted, BatteryState read, DateTimeOffset now)
    {
        // A different state wanted: the old command, and any back-off for it, no longer matter.
        if (_pendingWanted.HasValue && _pendingWanted.Value != wanted)
        {
            _pendingWanted = null;
        }

        if (_backOffWanted.HasValue && _backOffWanted.Value != wanted)
        {
            _backOffWanted = null;
        }

        bool revertedNow = false;
        bool warnNow = false;
        bool heldNow = false;

        if (_pendingWanted.HasValue)
        {
            DateTimeOffset readBackAt = _pendingSentAt + ReadBackAfter;
            if (now < readBackAt)
            {
                // The inverter shows what it was told for a while before reverting it, so a read now says nothing.
                return new WriteAssessment(WriteVerdict.WaitForReadBack, false, false, false, readBackAt);
            }

            _pendingWanted = null;
            if (read == wanted)
            {
                heldNow = _outage;
                _outage = false;
                _backOffWanted = null;
                OutageWanted = null;
                OutageRead = null;
                OutageSince = null;
            }
            else
            {
                _backOff = _backOffWanted.HasValue ? Min(_backOff * 2, MaxBackOff) : InitialBackOff;
                _backOffWanted = wanted;
                _backOffUntil = now + _backOff;
                revertedNow = true;
                warnNow = !_outage;
                if (!_outage)
                {
                    OutageSince = now;
                }

                _outage = true;
                OutageWanted = wanted;
                OutageRead = read;
            }
        }

        else if (read == wanted && _backOffWanted.HasValue)
        {
            // The inverter shows a state it was backed off from, with no command of ours in flight, so it is obeying.
            // (A wanted state that merely equals what is read, with no back-off for it, says nothing about obedience.)
            heldNow = _outage;
            _outage = false;
            _backOffWanted = null;
            OutageWanted = null;
            OutageRead = null;
            OutageSince = null;
        }

        if (read != wanted && _backOffWanted.HasValue && now < _backOffUntil)
        {
            return new WriteAssessment(WriteVerdict.BackedOff, revertedNow, warnNow, heldNow, _backOffUntil);
        }

        return new WriteAssessment(WriteVerdict.Send, revertedNow, warnNow, heldNow, null);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
