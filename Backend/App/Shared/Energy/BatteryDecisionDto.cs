using System.Collections.Generic;

namespace HomeAssistant.Shared.Energy;

/// <summary>
/// A change in what the battery controller told the inverter to do, and why (owner, 2026-12-01: "so we can see WHY we
/// imported before an export"). One is recorded each time the commanded state changes; it holds until the next.
/// Linked into the Functions app.
/// </summary>
public class BatteryDecisionDto
{
    /// <summary>ISO 8601 UTC.</summary>
    public string At { get; set; } = string.Empty;

    /// <summary>"NormalTOU" (self-use), "ForceCharging", "ForceDischarging" or "Stopped".</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>"zone" (a battery rule), "vpp" (an Axle event), "car" (paused while the car charges) or "default".</summary>
    public string Cause { get; set; } = string.Empty;

    /// <summary>A sentence for a tooltip, e.g. "Charging cheaply to 47% for the VPP export event at 17:00".</summary>
    public string Reason { get; set; } = string.Empty;

    public string? ZoneRuleId { get; set; }

    /// <summary>For cause "vpp", the event's start, ISO 8601 UTC.</summary>
    public string? VppEventStart { get; set; }

    public double? BatteryPercent { get; set; }
}

public class BatteryDecisionsDto
{
    public List<BatteryDecisionDto> Decisions { get; set; } = [];
}

/// <summary>
/// The controller's plan for the next VPP export event, replaced each time it changes: the floor export zones may not go
/// below and the level at which the battery is stopped, from now to the event's start. Lets the chart show what the
/// battery is keeping back and why. No event = no points.
/// </summary>
public class BatteryPlanDto
{
    public string GeneratedAt { get; set; } = string.Empty;

    public VppEventDto? Event { get; set; }

    /// <summary>
    /// The reserve and hold levels from now to the event's start, for the chart. Empty when the event lies in an Auto zone
    /// (Auto plans the event itself, so these would not be what the battery follows: the chart marks the Auto plan's own
    /// charge at the event's start from <see cref="Slots"/> instead), and for the stretches inside Auto zones before it.
    /// </summary>
    public List<BatteryPlanPointDto> Points { get; set; } = [];

    /// <summary>
    /// The event alone needs more than the battery holds above its floor (a small battery or a high export limit), so
    /// even a full battery cannot export at the limit for all of it. False when unknown (an older app).
    /// </summary>
    public bool EventExceedsBattery { get; set; }

    /// <summary>
    /// The Auto zone's plan, half hour by half hour to the end of tomorrow (owner, 2026-12-01), when the house has an
    /// Auto zone. Empty otherwise.
    /// </summary>
    public List<BatteryPlanSlotDto> Slots { get; set; } = [];

    /// <summary>
    /// The projection (owner, 2026-12-02): what the battery is expected to do, hour by hour, from now to the end of the
    /// seventh day after today. By the Auto plan's reckoning where there is an Auto zone, and by the battery rules where
    /// there is not. Includes the car only when it is already charging, Octopus has planned it, or the owner has set
    /// expected car charging windows (each point's <c>CarKwh</c>). Empty until the first one is
    /// made. Linked into the Functions app, which stores it as it is: deploy it first.
    /// </summary>
    public List<BatteryProjectionPointDto> Projection { get; set; } = [];

    /// <summary>
    /// Set while the inverter is locked or is ignoring the battery's commands (2026-12-02), null when there is no known
    /// problem; the battery page shows a warning for it. Linked into the Functions app, which stores it as it is, so
    /// deploy it first or an older build drops the field.
    /// </summary>
    public InverterStatusDto? Inverter { get; set; }

    /// <summary>
    /// The factors the planner's forecasts are tuned by and the error behind them (2026-12-02), null until the app has
    /// reported them. Linked into the Functions app, which stores it as it is: deploy it first or an older build drops it.
    /// </summary>
    public ForecastTuningDto? Tuning { get; set; }

    /// <summary>
    /// The stretches in the next 7 days that Octopus has planned a smart charge for and that the plan therefore prices below the
    /// published rate (Intelligent Octopus Go bills the whole house at the night rate then), 2026-12-03. The stored prices gain such a
    /// dip only once the live rate sensor flips, so the battery page draws these as a dashed "planned car charge" line until then.
    /// Empty when none. Linked into the Functions app, which stores it as it is: deploy it first or an older build drops the field.
    /// </summary>
    public List<DispatchPriceDto> DispatchPrices { get; set; } = [];

    /// <summary>
    /// The Octoplus sessions the battery page draws as bands (owner, 2026-12-08), from the earliest: Power Downs offered to the house's
    /// region or joined (the last weeks and to come), joined Power Ups, and booked Happy Hours. Empty when none. Linked into the
    /// Functions app, which stores it as it is: deploy it first or an older build drops the field.
    /// </summary>
    public List<OctoplusSessionDto> Sessions { get; set; } = [];

    /// <summary>
    /// Where the weather behind <see cref="Projection"/> was for (owner, 2026-12-10), so that a wrong home location shows on
    /// the page. Null when not reported (an older app, or no projection yet). Linked into the Functions app, which stores it
    /// as it is: deploy it first or an older build drops the field.
    /// </summary>
    public WeatherPlaceDto? Weather { get; set; }
}

/// <summary>
/// The place whose weather forecast the planner used. Never anything finer than a town or 0.1°: anyone with the house ID
/// can read it.
/// </summary>
public class WeatherPlaceDto
{
    /// <summary>False when no weather forecast was used and solar is the last week's average.</summary>
    public bool Used { get; set; }

    /// <summary>The nearest town to the location asked about; null when none is close enough to name it.</summary>
    public string? Place { get; set; }

    /// <summary>Only where there is no <see cref="Place"/>: the location to the nearest 0.1°, e.g. "56.9° N, 4.7° W".</summary>
    public string? Area { get; set; }
}

/// <summary>One Octoplus session, for the battery page.</summary>
public class OctoplusSessionDto
{
    /// <summary>"powerDown", "powerUp" or "happyHour".</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>ISO 8601 UTC.</summary>
    public string Start { get; set; } = string.Empty;

    /// <summary>ISO 8601 UTC.</summary>
    public string End { get; set; } = string.Empty;

    /// <summary>A Power Down's points for each kWh; null for the others, or where not said.</summary>
    public int? PointsPerKwh { get; set; }

    /// <summary>The house is in it. Only a Power Down is ever sent without: the others are known only once joined or booked.</summary>
    public bool Joined { get; set; }
}

/// <summary>A stretch the plan prices at a planned smart charge's import rate, for the battery page's price line.</summary>
public class DispatchPriceDto
{
    /// <summary>ISO 8601 UTC.</summary>
    public string Start { get; set; } = string.Empty;

    /// <summary>ISO 8601 UTC.</summary>
    public string End { get; set; } = string.Empty;

    /// <summary>The import price the plan uses in the stretch, in pence per kWh.</summary>
    public double ImportPence { get; set; }
}

/// <summary>
/// A problem with the inverter obeying the battery controller. Seen 2026-12-01 to 02: after a firmware update the
/// inverter read "Locked", accepted every mode write, and reverted it about 13 s later, so the battery never charged.
/// </summary>
public class InverterStatusDto
{
    /// <summary>The lock select's state as the inverter reports it ("Locked", "Unlocked", ...), when known.</summary>
    public string? LockState { get; set; }

    /// <summary>The lock state is "Locked".</summary>
    public bool Locked { get; set; }

    /// <summary>The inverter took a command and then reverted it, and no command has held since.</summary>
    public bool IgnoringCommands { get; set; }

    /// <summary>For <see cref="IgnoringCommands"/>: the state the controller wanted, e.g. "ForceCharging".</summary>
    public string? Wanted { get; set; }

    /// <summary>For <see cref="IgnoringCommands"/>: the state the inverter read back, e.g. "NormalTOU".</summary>
    public string? Reads { get; set; }

    /// <summary>For <see cref="IgnoringCommands"/>: when the first revert was confirmed, ISO 8601 UTC.</summary>
    public string? Since { get; set; }
}

/// <summary>One hour of the projection. Energy is for the hour (the first, partly past, hour counts only what is left of it).</summary>
public class BatteryProjectionPointDto
{
    /// <summary>The start of the hour, ISO 8601 UTC.</summary>
    public string At { get; set; } = string.Empty;

    /// <summary>Predicted charge at the end of the hour.</summary>
    public double SocPercent { get; set; }

    /// <summary>
    /// Predicted charge half way through the hour (at :30), when a slot ends there; null when none does (the first, part
    /// past, hour). Only for drawing (2026-12-02): the plan's slots are half hours, so a charge that stops at 11:30 was drawn
    /// as a straight line from 11:00 to 12:00 and looked like it ran half an hour too long. The older Functions app drops it,
    /// so deploy that first; without it the page draws the hourly line as before.
    /// </summary>
    public double? SocMidPercent { get; set; }

    /// <summary>Forecast solar and house use in the hour, as planned (use ×1.1; the owner's expected car charging is added to the use exactly, see <see cref="CarKwh"/>).</summary>
    public double SolarKwh { get; set; }

    public double LoadKwh { get; set; }

    /// <summary>
    /// The part of <see cref="LoadKwh"/> that is the car charging the owner expects (their "Expected car charging"
    /// windows), 0 when none are set. Already inside <see cref="LoadKwh"/>: house use without the car is the difference.
    /// </summary>
    public double CarKwh { get; set; }

    /// <summary>
    /// The part of <see cref="LoadKwh"/> that is the owner's "usage boosts" (extra energy they said they would use,
    /// 2026-12-02), 0 when none fall in the hour. Already inside <see cref="LoadKwh"/>, exactly. Linked into the
    /// Functions app, which stores it as it is: deploy it first or an older build drops the field.
    /// </summary>
    public double BoostKwh { get; set; }

    public double ImportKwh { get; set; }

    public double ExportKwh { get; set; }

    /// <summary>Solar expected to be lost because the battery is full and export is at its limit.</summary>
    public double ClippedKwh { get; set; }

    /// <summary>The hour's cost at its real prices, net of what a VPP event pays: negative is income.</summary>
    public double CostPence { get; set; }

    /// <summary>The action for most of the hour: "selfUse", "charge", "hold", "export" or "feedIn".</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Why, for the action that held for most of the hour.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// The action for the first and for the second half of the hour (slots that start before / at or after :30), each the one
    /// that held longest in it, with the planner's reasons; null for a half with no slot (the first, part-gone hour).
    /// Only for the planned-actions strip (2026-12-02): <see cref="Action"/> is one value for the whole hour, so a charge in
    /// 11:00-11:30 then a hold read as "charge" until 12:00. The older Functions app drops them (deploy it first); the strip
    /// then shows whole hours as before.
    /// </summary>
    public string? ActionFirstHalf { get; set; }

    public string? ReasonFirstHalf { get; set; }

    public string? ActionSecondHalf { get; set; }

    public string? ReasonSecondHalf { get; set; }

    /// <summary>Some of the hour is inside an Axle export event.</summary>
    public bool Vpp { get; set; }
}

/// <summary>
/// The prediction made for one local day, kept so the battery page can show it beside what happened (owner, 2026-12-02).
/// Stored once per house and day (the first one wins: it is the day-ahead prediction), pruned after 60 days. Linked into
/// the Functions app.
/// </summary>
public class ForecastSnapshotDto
{
    /// <summary>The local day, 'yyyy-MM-dd' (the house's wall clock).</summary>
    public string Date { get; set; } = string.Empty;

    /// <summary>When the projection it was taken from was made, ISO 8601 UTC. The points start at or after it.</summary>
    public string MadeAt { get; set; } = string.Empty;

    /// <summary>The projection's hourly points on that day, oldest first (23 to 25 of them when it covers the whole day).</summary>
    public List<BatteryProjectionPointDto> Points { get; set; } = [];

    /// <summary>
    /// The sunlight forecast the prediction's solar was worked out from (owner, 2026-12-10), so a bad solar day can be traced
    /// afterwards. Null when the app had none (no location, or Open-Meteo never answered) or is older than this field.
    /// </summary>
    public ForecastSunlightDto? Sunlight { get; set; }
}

/// <summary>
/// Open-Meteo's hourly sunlight as the app had it when it made a day's prediction, and where it asked about.
/// </summary>
public class ForecastSunlightDto
{
    /// <summary>The most hourly values kept: Open-Meteo is asked for 7 days back and 8 forward, 360 hours.</summary>
    public const int MaximumHours = 384;

    /// <summary>When the figures were fetched, ISO 8601 UTC.</summary>
    public string FetchedAt { get; set; } = string.Empty;

    /// <summary>The location sent to Open-Meteo (two decimal places). Kept in storage only: the Functions app never sends it out.</summary>
    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    /// <summary>The UTC start of the first hour, ISO 8601. Each value after it is the next hour.</summary>
    public string From { get; set; } = string.Empty;

    /// <summary>Shortwave radiation in W/m², hour by hour; null for an hour Open-Meteo gave nothing for.</summary>
    public List<double?> Wm2 { get; set; } = [];

    /// <summary>Whether this is worth storing: readable times, a sensible number of hours and a location on the globe.</summary>
    public bool IsValid() =>
        Wm2 is { Count: > 0 and <= MaximumHours }
        && DateTimeOffset.TryParse(FetchedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out _)
        && DateTimeOffset.TryParse(From, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out _)
        && Latitude is null or (>= -90 and <= 90)
        && Longitude is null or (>= -180 and <= 180);

    /// <summary>A copy safe to send to a browser: the figures without where the house is (the house ID is the only credential).</summary>
    public ForecastSunlightDto WithoutLocation() => new() { FetchedAt = FetchedAt, From = From, Wm2 = Wm2 };
}

public class ForecastSnapshotsDto
{
    public List<ForecastSnapshotDto> Snapshots { get; set; } = [];
}

public class BatteryPlanSlotDto
{
    /// <summary>ISO 8601 UTC.</summary>
    public string At { get; set; } = string.Empty;

    public double Hours { get; set; }

    /// <summary>"selfUse", "charge", "hold", "export" or "feedIn" (solar to the grid first, then the battery).</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Planned charge at the end of the slot.</summary>
    public double SocPercent { get; set; }

    /// <summary>Forecast solar and house use (without the car, with any usage boost added exactly) in the slot, as planned (use ×1.1).</summary>
    public double SolarKwh { get; set; }

    public double LoadKwh { get; set; }

    public double ImportKwh { get; set; }

    public double ExportKwh { get; set; }

    /// <summary>Solar the plan expects to lose because the battery is full and export is at its limit.</summary>
    public double ClippedKwh { get; set; }

    public string Reason { get; set; } = string.Empty;
}

public class BatteryPlanPointDto
{
    /// <summary>ISO 8601 UTC.</summary>
    public string At { get; set; } = string.Empty;

    /// <summary>Export zones may not take the battery below this.</summary>
    public double ReservePercent { get; set; }

    /// <summary>Below this the battery is stopped (or charged, if it can no longer wait).</summary>
    public double HoldPercent { get; set; }

    /// <summary>
    /// The reserve wanted more than a full battery (what the house draws until the event, plus the event itself, does not
    /// fit), so <see cref="ReservePercent"/> is cut to 100 and is not a target the battery could meet (2026-12-02: a house
    /// with a 15 kWh battery saw a flat 100% all day and read it as the aim). Absent from an older app's plan.
    /// </summary>
    public bool ReserveCapped { get; set; }
}
