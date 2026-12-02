using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace HomeAssistant.Services.Energy.Tariffs;

/// <summary>
/// Octopus's distribution regions (the letter that ends every tariff code, <c>E-1R-IOG-SMB-FIX-12M-26-10-01-F</c>) and how the
/// house's own is found without the account API (owner, 2026-12-02: never call it with the owner's key). Home Assistant's
/// Octopus integration puts the tariff code in an attribute of its electricity entities (<c>tariff_code</c> on the rate events,
/// <c>tariff</c> on the current-rate sensors); read from the live house on 2026-12-02.
/// </summary>
public static class TariffRegion
{
    /// <summary>The 14 GSP groups. There is no I and no O.</summary>
    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["A"] = "Eastern England",
        ["B"] = "East Midlands",
        ["C"] = "London",
        ["D"] = "Merseyside and North Wales",
        ["E"] = "West Midlands",
        ["F"] = "North East England",
        ["G"] = "North West England",
        ["H"] = "Southern England",
        ["J"] = "South East England",
        ["K"] = "South Wales",
        ["L"] = "South West England",
        ["M"] = "Yorkshire",
        ["N"] = "Southern Scotland",
        ["P"] = "Northern Scotland",
    };

    private static readonly Regex TariffCodePattern = new(@"\bE-[12]R-[A-Z0-9][A-Z0-9-]*-[A-P]\b", RegexOptions.Compiled);

    public static string? NameOf(string? region) => region != null && Names.TryGetValue(region, out string? name) ? name : null;

    /// <summary>The region at the end of a tariff code, or null when the code does not end in a known one.</summary>
    public static string? FromTariffCode(string? tariffCode)
    {
        if (string.IsNullOrWhiteSpace(tariffCode))
        {
            return null;
        }

        string[] parts = tariffCode.Trim().Split('-');
        if (parts.Length < 4 || parts[0] != "E" || parts[^1].Length != 1)
        {
            return null;
        }

        string region = parts[^1].ToUpperInvariant();
        return Names.ContainsKey(region) ? region : null;
    }

    /// <summary>The product code inside a tariff code: <c>E-1R-GO-VAR-22-10-14-F</c> is <c>GO-VAR-22-10-14</c>.</summary>
    public static string? ProductOf(string? tariffCode)
    {
        if (FromTariffCode(tariffCode) == null)
        {
            return null;
        }

        string[] parts = tariffCode!.Trim().Split('-');
        return parts.Length > 3 ? string.Join('-', parts[2..^1]) : null;
    }

    /// <summary>Every electricity tariff code that appears in the given texts (attribute values), in order, without repeats.</summary>
    public static List<string> FindTariffCodes(IEnumerable<string?> texts) =>
        [.. texts.Where(t => !string.IsNullOrEmpty(t))
            .SelectMany(t => TariffCodePattern.Matches(t!).Select(m => m.Value))
            .Distinct(StringComparer.Ordinal)];
}
