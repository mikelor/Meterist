using System.Globalization;
using Meterist.Core.Vendors;
using Meterist.Vendors.ClaudeEnterprise;

namespace Meterist.Vendors.Tests.ClaudeEnterprise;

/// <summary>The earliest day the cost endpoints accept, with the clock passed in so the answer does not depend on today.</summary>
public class ClaudeAnalyticsLookbackTests
{
    [Theory]
    [InlineData("2026-12-23", "2026-01-01")]   // 365 days back is still in 2025: the fixed floor applies
    [InlineData("2027-01-01", "2026-01-01")]   // exactly 365 days back is the floor itself
    [InlineData("2027-01-02", "2026-01-02")]   // from here the rolling limit is the later of the two
    [InlineData("2027-07-01", "2026-07-01")]
    public void EarliestAllowedStart_IsTheLaterOfTheFixedFloorAndThreeHundredSixtyFiveDaysBack(string today, string expected)
    {
        var now = DateTime.Parse(today, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        Assert.Equal(DateOnly.Parse(expected, CultureInfo.InvariantCulture), ClaudeAnalyticsLookback.EarliestAllowedStart(now));
    }

    [Fact]
    public void DescribeSkippedDays_WhenNothingIsBeforeTheStart_SaysNothing()
    {
        var period = new DateRange(new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 10));

        Assert.Null(ClaudeAnalyticsLookback.DescribeSkippedDays(period, new DateOnly(2026, 7, 1)));
        Assert.Null(ClaudeAnalyticsLookback.DescribeSkippedDays(period, new DateOnly(2026, 1, 1)));
    }

    [Fact]
    public void DescribeSkippedDays_CountsTheDaysBeforeTheStart_AndNamesTheRangeAndTheLimit()
    {
        var period = new DateRange(new DateOnly(2025, 12, 28), new DateOnly(2026, 1, 5));

        var note = ClaudeAnalyticsLookback.DescribeSkippedDays(period, new DateOnly(2026, 1, 1));

        Assert.NotNull(note);
        Assert.Contains("4 day(s) from 2025-12-28 to 2025-12-31", note);
        Assert.Contains("(2026-01-01)", note);
        Assert.Contains("left unchanged", note);
    }

    [Fact]
    public void DescribeSkippedDays_APeriodEntirelyBeforeTheStart_CountsOnlyItsOwnDays()
    {
        var period = new DateRange(new DateOnly(2025, 6, 1), new DateOnly(2025, 6, 3));

        var note = ClaudeAnalyticsLookback.DescribeSkippedDays(period, new DateOnly(2026, 1, 1));

        Assert.NotNull(note);
        Assert.Contains("3 day(s) from 2025-06-01 to 2025-06-03", note);
    }
}
