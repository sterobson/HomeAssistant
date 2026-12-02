using System.Collections.Generic;

namespace HomeAssistant.Shared.Energy;

/// <summary>
/// How the battery planner's forecasts are tuned from how wrong they have been (owner, 2026-12-02), published on
/// <see cref="BatteryPlanDto.Tuning"/> so the battery page can say "Planning use at ×1.05 and solar at ×0.94, from the last
/// 21 days". Linked into the Functions app, which stores the plan as it is: deploy it first or an older build drops the field.
/// </summary>
public class ForecastTuningDto
{
    /// <summary>The owner's switch (device setting <c>battery.forecastTuning</c>, on unless set false). Off means the planner uses its constants.</summary>
    public bool Enabled { get; set; }

    /// <summary>The factors below come from measured days (at least <see cref="MinimumDays"/> usable ones): false while it is still holding the constants, or when off.</summary>
    public bool Tuned { get; set; }

    /// <summary>The owner's second switch (device setting <c>battery.forecastTuningSolar</c>, off unless set true): the solar factors above are only applied when this is true; otherwise solar is planned as forecast.</summary>
    public bool SolarEnabled { get; set; }

    /// <summary>The factor the planner multiplies house use by (the planner's own margin, with a safety bias inside).</summary>
    public double UseFactor { get; set; }

    /// <summary>The factor for solar on days forecast sunnier than <see cref="SunnyAboveKwh"/>, and on duller days.</summary>
    public double SolarSunnyFactor { get; set; }

    public double SolarDullFactor { get; set; }

    /// <summary>A day whose raw solar forecast is at least this many kWh counts as sunny: the median of the recent days.</summary>
    public double SunnyAboveKwh { get; set; }

    /// <summary>Where the evidence says each factor should be; the factor above moves towards it by at most 0.02 a day.</summary>
    public double UseTarget { get; set; }

    public double SolarSunnyTarget { get; set; }

    public double SolarDullTarget { get; set; }

    /// <summary>Days measured and kept (up to <see cref="WindowDays"/>), those usable for house use, and those usable for solar.</summary>
    public int Days { get; set; }

    public int UseDays { get; set; }

    public int SolarDays { get; set; }

    public int MinimumDays { get; set; }

    public int WindowDays { get; set; }

    /// <summary>How far the raw house use forecast (no car) was from what happened, over those days.</summary>
    public ForecastErrorDto Use { get; set; } = new();

    /// <summary>The same for solar, all days together and then the sunny and dull ones apart.</summary>
    public ForecastErrorDto Solar { get; set; } = new();

    public ForecastErrorDto SolarSunny { get; set; } = new();

    public ForecastErrorDto SolarDull { get; set; } = new();

    /// <summary>The latest changes to the factors, newest first (a handful), each with its reason.</summary>
    public List<TuningChangeDto> Changes { get; set; } = [];
}

/// <summary>The raw forecast's error over the measured days, in the units of what it forecasts (kWh).</summary>
public class ForecastErrorDto
{
    public int Days { get; set; }

    /// <summary>(real − forecast) as a percentage of the forecast, summed over the days: positive means the forecast was too low.</summary>
    public double BiasPercent { get; set; }

    /// <summary>Mean over the days of |real − forecast| for the day's total.</summary>
    public double DailyErrorKwh { get; set; }

    /// <summary>Mean over the days of the mean |real − forecast| for one hour.</summary>
    public double HourlyErrorKwh { get; set; }

    /// <summary>With the factor in force, the percentage of days the planned total was at or above what really happened (about 50 means balanced); null where no single factor applies.</summary>
    public double? PlanAtOrAbovePercent { get; set; }
}

/// <summary>One change of the factors, or the reason it was not changed.</summary>
public class TuningChangeDto
{
    /// <summary>ISO 8601 UTC.</summary>
    public string At { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;
}
