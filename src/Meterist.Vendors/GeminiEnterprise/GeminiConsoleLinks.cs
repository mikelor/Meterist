using System.Globalization;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// Links from a stored turn back to its raw records in Google Cloud's console, so an evaluator can go from a row to the trace or the
/// log entry. Built from the project (which is in the tenant's credential, not on the turn), the trace ID and the log entry ID at the
/// moment a file or report is written; nothing here is stored. <b>The console URL formats are unverified:</b> they follow the forms
/// Google's console is known to use, and have not been opened against a real console. Every part is URL-encoded, and an input that
/// is not a plain id gives no link rather than a malformed one.
/// </summary>
public static class GeminiConsoleLinks
{
    private const string Host = "https://console.cloud.google.com/";

    /// <summary>The Cloud Trace page for a trace, or null when the project or trace ID is not a plain id.</summary>
    public static string? TraceUrl(string? project, string? traceId) =>
        GeminiIdentifiers.IsSafe(project) && GeminiIdentifiers.IsSafe(traceId)
            ? $"{Host}traces/explorer;traceId={Uri.EscapeDataString(traceId!)}?project={Uri.EscapeDataString(project!)}"
            : null;

    /// <summary>
    /// The Logs Explorer page for one log entry, found by its entry ID within an hour either side of when it was logged, or null when
    /// there is no entry ID, it holds a quote or a control character, or the project is not a plain id.
    /// </summary>
    public static string? LogEntryUrl(string? project, string? insertId, DateTime timestampUtc)
    {
        if (!GeminiIdentifiers.IsSafe(project) || string.IsNullOrWhiteSpace(insertId) || insertId.Length > 128
            || insertId.Any(c => c == '"' || c == '\\' || char.IsControl(c)))
        {
            return null;
        }

        var start = timestampUtc.AddHours(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var end = timestampUtc.AddHours(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var query = Uri.EscapeDataString($"insertId=\"{insertId}\"");
        return $"{Host}logs/query;query={query};timeRange={Uri.EscapeDataString(start + "/" + end)}?project={Uri.EscapeDataString(project!)}";
    }
}
