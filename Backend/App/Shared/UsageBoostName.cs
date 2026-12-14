using System.Text;

namespace HomeAssistant.Shared;

/// <summary>
/// The optional name of a planned usage (the usage kind of battery boost; owner, 2026-12-14): "Oven". One rule for the app and the
/// Functions app (this file is linked into both), so a name means the same wherever it is read or saved. Pure.
/// </summary>
public static class UsageBoostName
{
    /// <summary>The longest a name may be. Counted in characters as a person sees them (code points), never in UTF-16 halves.</summary>
    public const int MaxLength = 20;

    /// <summary>
    /// The name as it is kept: trimmed, null when empty or only white space, and cut to <see cref="MaxLength"/> characters when
    /// longer (a longer name is shortened rather than refused, so a save never fails over it). The cut never splits an emoji or other
    /// character written as two UTF-16 units, and a name already within the limit under either way of counting is returned as sent.
    /// </summary>
    public static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string trimmed = name.Trim();
        if (trimmed.Length <= MaxLength)
        {
            return trimmed;
        }

        StringBuilder kept = new();
        int count = 0;
        foreach (Rune rune in trimmed.EnumerateRunes())
        {
            if (count == MaxLength)
            {
                break;
            }

            kept.Append(rune.ToString());
            count++;
        }

        // The cut may leave white space at its end ("Washing machine and dryer" cut in a gap).
        string cut = kept.ToString().TrimEnd();
        return cut.Length == 0 ? null : cut;
    }
}
