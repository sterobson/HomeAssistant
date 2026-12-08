using HomeAssistant.Devices.Batteries;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Shared;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace HomeAssistant.Services.Energy.Octoplus;

/// <summary>Power Downs as the battery code sees them.</summary>
public interface IPowerDownExport
{
    /// <summary>The sessions and the trim the plan should assume.</summary>
    Task<PowerDownPlan> GetPlanAsync(DateTimeOffset now);

    /// <summary>
    /// The watts a forced export is held to now, <see cref="PowerDownRules.PowerDownExportTrimW"/> under
    /// <paramref name="fullLimitW"/>, or null to export at the full limit.
    /// </summary>
    Task<int?> TrimmedExportWAsync(DateTimeOffset now, double fullLimitW);

    /// <summary>Whether the owner has switched the trim on. While it is off, the remote control is not the app's to touch.</summary>
    Task<bool> TrimEnabledAsync();

    /// <summary>The sessions remembered, joined or not, from the earliest.</summary>
    IReadOnlyList<PowerDownSession> Sessions { get; }

    /// <summary>The joined session running now, or null.</summary>
    PowerDownSession? Running(DateTimeOffset now);

    /// <summary>The next moment a joined session starts or ends after <paramref name="now"/>, or null.</summary>
    DateTimeOffset? NextBoundaryAfter(DateTimeOffset now);

    event Action? Changed;
}

/// <summary>
/// Decides when a forced export is held under the inverter's limit (owner, 2026-12-08): at times of day that have had a Power Down in
/// the last <see cref="PowerDownRules.RememberDays"/> days, and at the full limit at every other time, during a joined session and
/// during a VPP export event. It decides only: <see cref="IRemoteExport"/> does the exporting, and the inverter's export-limit
/// setting is never written. Off unless <c>battery.powerDownExportTrim</c> is switched on.
/// </summary>
public sealed class PowerDownExport : IPowerDownExport
{
    /// <summary>The full limit is back this long before a session or event, so the inverter has it from the first minute.</summary>
    internal static readonly TimeSpan Lead = TimeSpan.FromMinutes(1);

    private readonly IPowerDownSessions _sessions;
    private readonly IVppEventSource _vppEvents;
    private readonly IDeviceSettingsPersistenceService _settings;
    private readonly IRemoteExport _remote;
    private readonly TimeProvider _time;
    private readonly ILogger<PowerDownExport> _logger;

    public PowerDownExport(IPowerDownSessions sessions, IVppEventSource vppEvents, IDeviceSettingsPersistenceService settings,
        IRemoteExport remote, TimeProvider time, ILogger<PowerDownExport> logger)
    {
        _sessions = sessions;
        _vppEvents = vppEvents;
        _settings = settings;
        _remote = remote;
        _time = time;
        _logger = logger;
        _sessions.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;

    public IReadOnlyList<PowerDownSession> Sessions => _sessions.Sessions;

    public async Task<PowerDownPlan> GetPlanAsync(DateTimeOffset now)
    {
        try
        {
            IReadOnlyList<PowerDownSession> sessions = _sessions.Sessions;
            double trimKw = sessions.Count > 0 && await TrimEnabledAsync() && _remote.Available
                ? PowerDownRules.PowerDownExportTrimW / 1000.0
                : 0;
            return new PowerDownPlan(sessions, trimKw);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the Power Down plan; planning without it");
            return PowerDownPlan.None;
        }
    }

    public async Task<int?> TrimmedExportWAsync(DateTimeOffset now, double fullLimitW)
    {
        try
        {
            // A limit that cannot be read is not guessed at: the full-limit export needs no number.
            if (fullLimitW <= PowerDownRules.PowerDownExportTrimW * 2 || !await TrimEnabledAsync())
            {
                return null;
            }

            DateTimeOffset until = now + Lead;
            return PowerDownRules.TrimApplies(_sessions.Sessions, _vppEvents.EventsBetween(now, until) ?? [], now, until, _time.LocalTimeZone)
                ? PowerDownRules.TrimmedLimitW((int)Math.Round(fullLimitW))
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not work out whether to trim the export; using the full limit");
            return null;
        }
    }

    public async Task<bool> TrimEnabledAsync()
    {
        try
        {
            BatterySettingsDto? battery = (await _settings.GetSettingsAsync())?.Battery;

            // Off unless chosen, until the owner has watched the supervised test (tools/ha/remote-export-test.cjs).
            return (battery?.PowerDownEnabled ?? true) && battery?.PowerDownExportTrim == true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read whether the export trim is on; taking it as off");
            return false;
        }
    }

    public PowerDownSession? Running(DateTimeOffset now) =>
        PowerDownRules.JoinedBetween(_sessions.Sessions, now, now.AddTicks(1));

    public DateTimeOffset? NextBoundaryAfter(DateTimeOffset now) =>
        _sessions.Sessions.Where(s => s.Joined).SelectMany(s => new[] { s.Start, s.End }).Where(t => t > now)
            .Select(t => (DateTimeOffset?)t).Min();
}
