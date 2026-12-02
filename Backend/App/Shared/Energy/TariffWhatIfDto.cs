using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace HomeAssistant.Shared.Energy;

/// <summary>
/// The battery page's "Tariff what-if" (owner, 2026-12-02): what a past month would have cost on another Octopus tariff with
/// the same use. The page posts it to the Functions app (<c>tariff-whatif</c>), which relays it to the NetDaemon app over
/// SignalR (<c>tariff-whatif-request</c>); the app prices the month and answers with <see cref="TariffWhatIfResultDto"/>
/// messages (<c>tariff-whatif-result</c>), the first as soon as the repriced figures are known and the last once the battery
/// has been planned for every tariff. Linked into the Functions app, which checks the request again before relaying: deploy it
/// first.
/// </summary>
public class TariffWhatIfRequestDto
{
    private static readonly Regex MonthPattern = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);

    /// <summary>Export tariff paired with every import tariff that has no export of its own: Outgoing Octopus (the flat variable one).</summary>
    public const string ExportOutgoing = "outgoing";

    /// <summary>Outgoing Fixed: the current 12-month fixed Smart Export Guarantee product.</summary>
    public const string ExportFixed = "fixed";

    /// <summary>Chosen by the Functions app, echoed in every result so the page knows which request it answers.</summary>
    public string RequestId { get; set; } = string.Empty;

    /// <summary>The local calendar month to price, <c>yyyy-MM</c>.</summary>
    public string Month { get; set; } = string.Empty;

    /// <summary>Distribution region letter A-P (Octopus's GSP group). Empty: the app reads it from the house's own tariff code.</summary>
    public string? Region { get; set; }

    /// <summary><see cref="ExportOutgoing"/> or <see cref="ExportFixed"/>.</summary>
    public string Export { get; set; } = ExportOutgoing;

    /// <summary>
    /// The import tariffs the page may ask for, in the order of the table: the ids of <c>TariffCatalog</c>'s families. They live here because the
    /// Functions app, which checks the request, links this file and cannot see the catalog; a test pins the two lists together.
    /// </summary>
    public static readonly IReadOnlyList<string> KnownTariffIds = ["iog", "go", "flux", "agile", "cosy", "tracker", "flexible"];

    /// <summary>
    /// Which import tariffs to price, by id (owner, 2026-12-02: the page offered no way to choose them). Null or empty means all of
    /// <see cref="KnownTariffIds"/>, which is what an older page sends. The house's own tariff is always priced as well, even when it is
    /// not listed, because every saving is measured against it.
    /// </summary>
    public List<string>? Tariffs { get; set; }

    public static bool IsValidMonth(string? month) => month != null && MonthPattern.IsMatch(month);

    /// <summary>Only known ids, each once. A null or empty list is valid (it means all).</summary>
    public static bool IsValidTariffs(List<string>? tariffs) =>
        tariffs == null || (tariffs.Count <= KnownTariffIds.Count && tariffs.All(KnownTariffIds.Contains) && tariffs.Distinct().Count() == tariffs.Count);

    public static bool IsValidRegion(string? region) => string.IsNullOrEmpty(region) || (region.Length == 1 && region[0] is >= 'A' and <= 'P' and not 'I' and not 'O');

    public static bool IsValidExport(string? export) => export is ExportOutgoing or ExportFixed;

    public bool IsValid() => IsValidMonth(Month) && IsValidRegion(Region) && IsValidExport(Export) && IsValidTariffs(Tariffs);
}

/// <summary>What a month costs on one tariff, in pence, split the way the page shows it.</summary>
public class TariffCostDto
{
    public double ImportPence { get; set; }

    /// <summary>What the export earned, as a positive number.</summary>
    public double ExportPence { get; set; }

    /// <summary>Standing charge for every day of the month, including days with missing data.</summary>
    public double StandingPence { get; set; }

    /// <summary>The car's share of <see cref="ImportPence"/>: its energy at the import rate of the half hours it was charged in.</summary>
    public double CarPence { get; set; }

    /// <summary>Planned figures only: the battery's change in charge over the month, valued at the cheapest import rate (negative: charge left over).</summary>
    public double ChargeAdjustmentPence { get; set; }

    /// <summary>Import - export + standing + charge adjustment.</summary>
    public double TotalPence { get; set; }

    public double ImportKwh { get; set; }

    public double ExportKwh { get; set; }

    /// <summary>Planned figures only: solar the inverter could not send anywhere.</summary>
    public double ClippedKwh { get; set; }

    /// <summary>Planned figures only: the battery's charge at the start and the end of the replay, %.</summary>
    public double StartChargePercent { get; set; }

    public double EndChargePercent { get; set; }
}

public class TariffDayDto
{
    /// <summary>Local date, <c>yyyy-MM-dd</c>.</summary>
    public string Date { get; set; } = string.Empty;

    /// <summary>Repriced total for the day, standing charge included; null for a day with no data at all.</summary>
    public double? RepricedPence { get; set; }

    /// <summary>Planned total for the day; null before it is worked out or on a day with no data.</summary>
    public double? PlannedPence { get; set; }
}

/// <summary>One import tariff (with its export) as priced for the month.</summary>
public class TariffResultDto
{
    /// <summary>iog, go, flux, agile, cosy, tracker or flexible.</summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>The Octopus product used, so a changed version can be seen ("IOG-SMB-FIX-12M-26-10-27").</summary>
    public string? ImportProduct { get; set; }

    public string? ExportProduct { get; set; }

    public string? ExportName { get; set; }

    /// <summary>True when this is the tariff the house is on.</summary>
    public bool Current { get; set; }

    /// <summary>False when it cannot be priced for this region and month; then <see cref="Reason"/> says why. Never priced at 0p.</summary>
    public bool Available { get; set; }

    public string? Reason { get; set; }

    /// <summary>The tariff's own rules that are listed, not modelled.</summary>
    public List<string> Rules { get; set; } = [];

    /// <summary>Pence per kWh, the cheapest and dearest import rate in the month, for the page's one-line summary.</summary>
    public double? CheapestImportPence { get; set; }

    public double? DearestImportPence { get; set; }

    /// <summary>The standing charge per day on the month's first day, pence.</summary>
    public double? StandingPencePerDay { get; set; }

    /// <summary>The same grid import and export, priced at this tariff.</summary>
    public TariffCostDto? Repriced { get; set; }

    /// <summary>The same house use and solar with the battery planned for this tariff; null until it is worked out.</summary>
    public TariffCostDto? Planned { get; set; }

    /// <summary>Why <see cref="Planned"/> is missing when it is not just pending.</summary>
    public string? PlannedReason { get; set; }

    public List<TariffDayDto> Days { get; set; } = [];
}

public class TariffMissingDayDto
{
    public string Date { get; set; } = string.Empty;

    public int MissingHours { get; set; }
}

/// <summary>How much of the month the stored history covers. Missing hours are left out of every figure alike, never filled.</summary>
public class TariffDataQualityDto
{
    public int DaysInMonth { get; set; }

    public int DaysComplete { get; set; }

    /// <summary>Days with some hours but not all.</summary>
    public int DaysPartial { get; set; }

    /// <summary>Days with no hours at all.</summary>
    public int DaysEmpty { get; set; }

    /// <summary>Real hours in the month (a clock change makes it 743 or 745 rather than 744).</summary>
    public int ExpectedHours { get; set; }

    public int CoveredHours { get; set; }

    public int MissingHours { get; set; }

    public List<TariffMissingDayDto> MissingDays { get; set; } = [];

    /// <summary>Hours taken to be the car charging (more than 3 kWh in the hour).</summary>
    public int CarHours { get; set; }

    public double CarKwh { get; set; }
}

public class TariffActualDto
{
    public TariffCostDto Cost { get; set; } = new();

    /// <summary>Which tariff's standing charge was added, or null when the house's tariff could not be matched to one (then none was).</summary>
    public string? StandingFrom { get; set; }

    public List<TariffDayDto> Days { get; set; } = [];
}

/// <summary>
/// What the NetDaemon app answers with. Always sent, even when it cannot price the month. Each message carries everything known
/// so far, so the page replaces what it showed; <see cref="Final"/> marks the last.
/// </summary>
public class TariffWhatIfResultDto
{
    public string RequestId { get; set; } = string.Empty;

    public bool Ok { get; set; }

    public string? Error { get; set; }

    public bool Retry { get; set; }

    /// <summary>False while the battery is still being planned for some tariff.</summary>
    public bool Final { get; set; }

    public string GeneratedAt { get; set; } = string.Empty;

    public string Month { get; set; } = string.Empty;

    public string? Region { get; set; }

    public string? RegionName { get; set; }

    /// <summary><c>request</c> (the page said), <c>tariff code</c> (read from the house's own import tariff).</summary>
    public string? RegionSource { get; set; }

    public string? CurrentTariffCode { get; set; }

    /// <summary>Id of the tariff the house is on among the rows, or null.</summary>
    public string? CurrentId { get; set; }

    public TariffDataQualityDto? Data { get; set; }

    public TariffActualDto? Actual { get; set; }

    public List<TariffResultDto> Tariffs { get; set; } = [];

    /// <summary>How the figures were made, listed for the page (the caveats).</summary>
    public List<string> Notes { get; set; } = [];

    /// <summary>Seconds the planning took, for the log and the page's footer.</summary>
    public double PlanningSeconds { get; set; }
}
