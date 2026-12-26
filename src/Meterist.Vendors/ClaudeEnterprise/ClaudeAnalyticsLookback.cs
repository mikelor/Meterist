using Meterist.Core.Vendors;

namespace Meterist.Vendors.ClaudeEnterprise;

/// <summary>
/// The earliest day the Claude Enterprise analytics cost endpoints accept: <c>starting_at</c> "must be within last 365 days, no
/// earlier than 2026-01-01T00:00:00Z", both bounds enforced by the API itself. One rule for both cost clients, so what each asks
/// for, and what the extractor may therefore fill in, cannot drift apart.
/// </summary>
public static class ClaudeAnalyticsLookback
{
    public static readonly DateOnly EarliestDate = new(2026, 1, 1);

    public const int MaxDays = 365;

    /// <summary>The later of 2026-01-01 and 365 days before <paramref name="utcNow"/>.</summary>
    public static DateOnly EarliestAllowedStart(DateTime utcNow)
    {
        var byLookback = DateOnly.FromDateTime(utcNow.AddDays(-MaxDays));
        return byLookback > EarliestDate ? byLookback : EarliestDate;
    }

    /// <summary>
    /// A run-output note for the days of <paramref name="period"/> that fall before <paramref name="effectiveStart"/>, or null when
    /// there are none. Those days were not read, so nothing was pulled for them and nothing stored for them was changed.
    /// </summary>
    public static string? DescribeSkippedDays(DateRange period, DateOnly effectiveStart)
    {
        if (effectiveStart <= period.Start)
        {
            return null;
        }

        var lastSkipped = effectiveStart.AddDays(-1) < period.End ? effectiveStart.AddDays(-1) : period.End;
        var count = lastSkipped.DayNumber - period.Start.DayNumber + 1;

        return $"{count} day(s) from {period.Start:yyyy-MM-dd} to {lastSkipped:yyyy-MM-dd} are before the earliest day the API accepts "
            + $"({effectiveStart:yyyy-MM-dd}), so they were not pulled and what is stored for them was left unchanged";
    }
}
