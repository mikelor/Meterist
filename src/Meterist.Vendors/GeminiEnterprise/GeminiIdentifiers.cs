using System.Text.RegularExpressions;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// Checks for the Google Cloud ids a Gemini credential carries (project, location, user store, app). They are put into URL
/// paths and log filters, so only the characters Google allows in such ids are accepted; anything else is refused before a
/// request is built. Messages name the setting, never its value.
/// </summary>
public static partial class GeminiIdentifiers
{
    /// <summary>Returns the value when it is a plausible Google Cloud id, and throws otherwise.</summary>
    public static string RequireSafe(string? value, string setting)
    {
        if (string.IsNullOrWhiteSpace(value) || !SafeId().IsMatch(value))
        {
            throw new InvalidOperationException(
                $"The Gemini credential setting {setting} is missing or has a character not allowed in a Google Cloud id.");
        }

        return value;
    }

    // \z, not $: $ also matches before a final newline, which would let "id\n" through.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.:-]*\\z")]
    private static partial Regex SafeId();
}
