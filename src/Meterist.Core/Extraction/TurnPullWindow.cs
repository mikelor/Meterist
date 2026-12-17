using System.Globalization;
using System.Text.RegularExpressions;

namespace Meterist.Core.Extraction;

/// <summary>
/// The time window of a turn pull or a run label: UTC always, given either as a point in time or as how long ago, and kept inside
/// what the vendor's logs still hold. Pure, with the clock passed in.
/// </summary>
public static partial class TurnPullWindow
{
    /// <summary>The vendor keeps traces and default-bucket logs for 30 days, so a pull can look back no further and span no more.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>
    /// How far past the retention a window's start may be when it is checked. A relative start such as <c>30d</c> is measured from one
    /// reading of the clock and checked again against a later one (the pull validates its window itself), so a start of exactly the
    /// retention is a few milliseconds too old by then; without this a start of exactly 30 days could never be pulled. The vendor's
    /// own cut-off is not exact to the second either, and a read that reaches this far back simply returns what still exists.
    /// </summary>
    public static readonly TimeSpan ClockGrace = TimeSpan.FromMinutes(1);

    /// <summary>The window a pull covers when no start is given.</summary>
    public static readonly TimeSpan DefaultLookback = TimeSpan.FromHours(24);

    /// <summary>
    /// Reads <paramref name="text"/> as a UTC time: an ISO date or date-time (a time with no zone is UTC), or how long ago as a whole
    /// number and a unit (<c>m</c> minutes, <c>h</c> hours, <c>d</c> days, <c>w</c> weeks), for example <c>24h</c> or <c>7d</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The text is neither. Names the option, never echoes more than the option name.</exception>
    public static DateTime Parse(string text, DateTime nowUtc, string optionName)
    {
        var value = text.Trim();
        var relative = Relative().Match(value);
        if (relative.Success)
        {
            var amount = long.Parse(relative.Groups["n"].Value, CultureInfo.InvariantCulture);
            var span = relative.Groups["u"].Value switch
            {
                "m" => TimeSpan.FromMinutes(amount),
                "h" => TimeSpan.FromHours(amount),
                "d" => TimeSpan.FromDays(amount),
                _ => TimeSpan.FromDays(7 * amount),
            };

            // A huge amount is not a time this clock can express, and is not a window that could be read anyway.
            return span > TimeSpan.FromDays(3650) ? throw Bad(optionName) : nowUtc - span;
        }

        // Only the documented ISO forms are accepted: the general parser also reads things like "12:30" (today's date, from the machine's
        // clock), "3.5" or "1/2/3", which would silently become some other time.
        if (IsoTime().IsMatch(value)
            && DateTimeOffset.TryParse(
                value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed.UtcDateTime;
        }

        throw Bad(optionName);

        static InvalidOperationException Bad(string name) => new(
            $"{name} is not a time. Use an ISO date or date-time in UTC (2026-12-01 or 2026-12-01T10:00:00Z) or how long ago (30m, 24h, 7d).");
    }

    /// <summary>
    /// Checks a window against what the vendor still holds.
    /// </summary>
    /// <exception cref="InvalidOperationException">The window is empty or backwards, longer than the retention, or starts before it.</exception>
    public static void Validate(DateTime since, DateTime until, DateTime nowUtc)
    {
        if (until <= since)
        {
            throw new InvalidOperationException("The end of the window must be after its start.");
        }

        if (until - since > Retention)
        {
            throw new InvalidOperationException(
                $"The window is longer than {Retention.TotalDays:0} days, which is how long the vendor keeps its logs. Pull it in pieces.");
        }

        if (nowUtc - since > Retention + ClockGrace)
        {
            throw new InvalidOperationException(
                $"The window starts more than {Retention.TotalDays:0} days ago, which is older than the vendor keeps its logs, so it cannot be read. "
                + $"Start a little inside the limit, for example {Retention.TotalDays - 1:0}d.");
        }
    }

    /// <summary>
    /// The window for a pull: <paramref name="until"/> defaults to now and <paramref name="since"/> to 24 hours before the end, and the
    /// result must lie inside what the vendor still holds.
    /// </summary>
    /// <exception cref="InvalidOperationException">The window is empty or backwards, longer than the retention, or starts before it.</exception>
    public static (DateTime Since, DateTime Until) ResolveForPull(string? since, string? until, DateTime nowUtc)
    {
        var end = string.IsNullOrWhiteSpace(until) ? nowUtc : Parse(until, nowUtc, "--until");
        var start = string.IsNullOrWhiteSpace(since) ? Minus(end, DefaultLookback) : Parse(since, nowUtc, "--since");

        // The log has nothing after now, and asking past it only widens the query.
        if (end > nowUtc)
        {
            end = nowUtc;
        }

        Validate(start, end, nowUtc);

        return (start, end);
    }

    /// <summary>
    /// The window for reading already-stored turns (list, export): <paramref name="until"/> defaults to now and <paramref name="since"/> to
    /// 24 hours before it. Any age is allowed, because the turns are in Meterist's own database and not the vendor's logs.
    /// </summary>
    /// <exception cref="InvalidOperationException">An end is unreadable, or the window is empty or backwards.</exception>
    public static (DateTime Since, DateTime Until) ResolveForQuery(string? since, string? until, DateTime nowUtc)
    {
        var end = string.IsNullOrWhiteSpace(until) ? nowUtc : Parse(until, nowUtc, "--until");
        var start = string.IsNullOrWhiteSpace(since) ? Minus(end, DefaultLookback) : Parse(since, nowUtc, "--since");
        if (end <= start)
        {
            throw new InvalidOperationException("The end of the window must be after its start.");
        }

        return (start, end);
    }

    /// <summary>
    /// The window for labelling already-stored turns: both ends are required and may be any time, because the turns are in
    /// Meterist's own database, not the vendor's logs.
    /// </summary>
    /// <exception cref="InvalidOperationException">An end is missing or unreadable, or the window is empty or backwards.</exception>
    public static (DateTime Since, DateTime Until) ResolveForStored(string? since, string? until, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(since) || string.IsNullOrWhiteSpace(until))
        {
            throw new InvalidOperationException("Both --since and --until are needed to say which turns to label.");
        }

        var start = Parse(since, nowUtc, "--since");
        var end = Parse(until, nowUtc, "--until");
        if (end <= start)
        {
            throw new InvalidOperationException("The end of the window must be after its start.");
        }

        return (start, end);
    }

    // Lowercase only: "30M" would otherwise read as minutes when someone may mean months.
    // A date near the start of time minus a day would throw; it is clamped instead, and then fails the window checks like any other.
    private static DateTime Minus(DateTime time, TimeSpan span) => time < DateTime.MinValue + span ? DateTime.MinValue : time - span;

    [GeneratedRegex(@"^(?<n>[0-9]{1,6})(?<u>[mhdw])\z")]
    private static partial Regex Relative();

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}([T ][0-9]{2}:[0-9]{2}(:[0-9]{2}(\.[0-9]{1,7})?)?)?(Z|[+-][0-9]{2}:[0-9]{2})?\z")]
    private static partial Regex IsoTime();
}
