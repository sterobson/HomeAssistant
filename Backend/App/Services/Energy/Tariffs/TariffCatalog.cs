using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace HomeAssistant.Services.Energy.Tariffs;

/// <summary>An entry of Octopus's public product list (<c>/v1/products/</c>), the fields the what-if needs.</summary>
public class OctopusProduct
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("direction")]
    public string Direction { get; set; } = string.Empty;

    [JsonPropertyName("full_name")]
    public string FullName { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("is_variable")]
    public bool IsVariable { get; set; }

    [JsonPropertyName("is_tracker")]
    public bool IsTracker { get; set; }

    [JsonPropertyName("is_prepay")]
    public bool IsPrepay { get; set; }

    [JsonPropertyName("is_business")]
    public bool IsBusiness { get; set; }

    [JsonPropertyName("is_restricted")]
    public bool IsRestricted { get; set; }

    [JsonPropertyName("available_from")]
    public DateTimeOffset? AvailableFrom { get; set; }

    [JsonPropertyName("available_to")]
    public DateTimeOffset? AvailableTo { get; set; }

    [JsonPropertyName("brand")]
    public string Brand { get; set; } = string.Empty;

    public bool IsImport => string.Equals(Direction, "IMPORT", StringComparison.OrdinalIgnoreCase);

    public bool IsExport => string.Equals(Direction, "EXPORT", StringComparison.OrdinalIgnoreCase);
}

public class OctopusProductList
{
    [JsonPropertyName("next")]
    public string? Next { get; set; }

    [JsonPropertyName("results")]
    public List<OctopusProduct> Results { get; set; } = [];
}

/// <summary>
/// One row of the what-if table: an import tariff with its export. <see cref="Unavailable"/> is set when Octopus lists no such
/// product for the month, and the row is then shown as unavailable (never priced at 0p).
/// </summary>
/// <param name="CarAtNightRate">
/// True for Intelligent Go: Octopus bills the whole house at the night rate while it smart-charges the car, whenever that is,
/// and the published rates do not contain those dispatches. The repriced figure therefore prices hours the car charged in at
/// the night rate on this tariff, as <c>AutoPlanService.BuildSlots</c> does for the live plan.
/// </param>
public sealed record TariffOption(string Id, string Name, string? ImportProduct, string? ExportProduct, string? ExportName,
    string? Unavailable, IReadOnlyList<string> Rules, bool CarAtNightRate);

/// <summary>
/// Which Octopus products stand for "Intelligent Go, Go, Flux, Agile, Cosy, Tracker and Flexible" (owner, 2026-12-02). Chosen from
/// the product list as it stood at the start of the month, the versions a customer could have been on then: asking for
/// <em>today's</em> versions priced November on tariffs that did not yet exist. Matching is by product code prefix and
/// direction, from the list read on 2026-12-02 (see <c>Backend/Tests/TariffCatalogTests.cs</c>, which holds an excerpt).
/// </summary>
public static class TariffCatalog
{
    private const string NotListed = "Octopus has no {0} product listed for this month";

    private sealed record Family(string Id, string Name, Func<OctopusProduct, bool> Import, string? OwnExportPrefix, string? OwnExportName,
        bool CarAtNightRate, string[] Rules);

    private static readonly Family[] Families =
    [
        new("iog", "Intelligent Go",
            p => (p.Code.StartsWith("IOG-SMB-", StringComparison.Ordinal) || p.Code.StartsWith("INTELLI-VAR-", StringComparison.Ordinal)
                    || p.Code.StartsWith("INTELLI-FIX-", StringComparison.Ordinal))
                && !p.Code.Contains("-OEV-", StringComparison.Ordinal)
                && !p.DisplayName.Contains("Max", StringComparison.OrdinalIgnoreCase)
                && !p.DisplayName.Contains("Flux", StringComparison.OrdinalIgnoreCase),
            null, null, true,
            [
                "Night rate 23:30-05:30. Octopus bills the house at the night rate whenever it smart-charges the car, whenever that is; the published rates do not contain those dispatches, so repricing finds the hours from what the house really paid (or, without that, from the hours the car charged in).",
                "The tariff's cap on smart-charging hours a day (6) is not modelled.",
                "Needs a compatible car or charger, as the house has."
            ]),
        new("go", "Go",
            p => p.Code.StartsWith("GO-", StringComparison.Ordinal), null, null, false,
            [
                "Night rate 00:30-05:30.",
                "No smart-charging dispatches: car charging outside the night rate pays the day rate."
            ]),
        new("flux", "Flux",
            p => p.Code.StartsWith("FLUX-IMPORT-", StringComparison.Ordinal), "FLUX-EXPORT-", "Flux export", false,
            [
                "Cheap 02:00-05:00, peak 16:00-19:00, paired with Flux export.",
                "Octopus expects the battery to be charged in the cheap window and discharged in the peak; that requirement is not modelled and is not checked."
            ]),
        new("agile", "Agile",
            p => p.Code.StartsWith("AGILE-", StringComparison.Ordinal) && !p.Code.StartsWith("AGILE-OUTGOING-", StringComparison.Ordinal),
            "AGILE-OUTGOING-", "Agile Outgoing", false,
            [
                "Half-hourly prices from the day-ahead wholesale market, capped at 100p; paired with Agile Outgoing.",
                "Planned with the real prices of each half hour, which a customer only knows the day before."
            ]),
        new("cosy", "Cosy",
            p => p.Code.StartsWith("COSY-", StringComparison.Ordinal), null, null, false,
            [
                "Three cheap periods a day, designed for heat pumps; not a tariff for a house with a car."
            ]),
        new("tracker", "Tracker",
            p => p.IsTracker || p.Code.StartsWith("SILVER-", StringComparison.Ordinal) || p.Code.StartsWith("TRACKER-", StringComparison.Ordinal), null, null, false,
            [
                "One price a day that follows the wholesale market; the day's rate is used for every half hour."
            ]),
        new("flexible", "Flexible",
            p => p.Code.StartsWith("VAR-", StringComparison.Ordinal), null, null, false,
            [
                "One rate all day, revised each quarter with the price cap; the month's own rate is used."
            ]),
    ];

    /// <summary>The rows for a month, from the products available at its start. <paramref name="export"/> is <see cref="HomeAssistant.Shared.Energy.TariffWhatIfRequestDto.ExportOutgoing"/> or <c>ExportFixed</c>.</summary>
    public static List<TariffOption> Choose(IReadOnlyList<OctopusProduct> products, string export)
    {
        List<OctopusProduct> usable = [.. products.Where(p => p.Brand is "" or "OCTOPUS_ENERGY" && !p.IsPrepay && !p.IsBusiness && !p.IsRestricted)];
        bool fixedExport = export == HomeAssistant.Shared.Energy.TariffWhatIfRequestDto.ExportFixed;
        OctopusProduct? generalExport = fixedExport
            ? Newest(usable.Where(p => p.IsExport && (p.Code.StartsWith("OUTGOING-SEG-FIX-12M-", StringComparison.Ordinal) || p.Code.StartsWith("OUTGOING-FIX-12M-", StringComparison.Ordinal))))
            : Newest(usable.Where(p => p.IsExport && p.Code.StartsWith("OUTGOING-VAR-", StringComparison.Ordinal)));
        string generalExportName = fixedExport ? "Outgoing Fixed" : "Outgoing Octopus";

        List<TariffOption> options = [];
        foreach (Family f in Families)
        {
            OctopusProduct? import = Newest(usable.Where(p => p.IsImport && f.Import(p)));
            if (import == null)
            {
                options.Add(new TariffOption(f.Id, f.Name, null, null, null, string.Format(NotListed, f.Name), f.Rules, f.CarAtNightRate));
                continue;
            }

            OctopusProduct? exportProduct;
            string exportName;
            if (f.OwnExportPrefix != null)
            {
                exportProduct = Newest(usable.Where(p => p.IsExport && p.Code.StartsWith(f.OwnExportPrefix, StringComparison.Ordinal)));
                exportName = f.OwnExportName!;
            }
            else
            {
                exportProduct = generalExport;
                exportName = generalExportName;
            }

            if (exportProduct == null)
            {
                options.Add(new TariffOption(f.Id, f.Name, import.Code, null, null, string.Format(NotListed, exportName), f.Rules, f.CarAtNightRate));
                continue;
            }

            options.Add(new TariffOption(f.Id, f.Name, import.Code, exportProduct.Code, exportName, null, f.Rules, f.CarAtNightRate));
        }

        return options;
    }

    /// <summary>The row id that an import tariff code belongs to ("E-1R-IOG-SMB-FIX-12M-26-10-01-F" is "iog"), or null for a product not among the rows.</summary>
    public static string? FamilyOf(string? tariffCode)
    {
        string? product = TariffRegion.ProductOf(tariffCode);
        if (product == null)
        {
            return null;
        }

        OctopusProduct probe = new() { Code = product, Direction = "IMPORT", DisplayName = string.Empty };
        return Families.FirstOrDefault(f => f.Import(probe))?.Id;
    }

    /// <summary>Variable beats fixed (a fixed product is a 12-month commitment, which the what-if is not offering), then the newest.</summary>
    private static OctopusProduct? Newest(IEnumerable<OctopusProduct> candidates) =>
        candidates.OrderByDescending(p => p.IsVariable).ThenByDescending(p => p.AvailableFrom ?? DateTimeOffset.MinValue).FirstOrDefault();
}
