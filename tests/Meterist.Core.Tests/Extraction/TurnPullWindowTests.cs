using Meterist.Core.Extraction;

namespace Meterist.Core.Tests.Extraction;

public class TurnPullWindowTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("30m", 2026, 12, 16, 11, 30)]
    [InlineData("24h", 2026, 12, 15, 12, 0)]
    [InlineData("7d", 2026, 12, 9, 12, 0)]
    [InlineData("2w", 2026, 12, 2, 12, 0)]
    [InlineData("  3d  ", 2026, 12, 13, 12, 0)]
    public void Parse_ReadsHowLongAgo(string text, int y, int mo, int d, int h, int mi) =>
        Assert.Equal(new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc), TurnPullWindow.Parse(text, Now, "--since"));

    [Theory]
    [InlineData("2026-12-01", 2026, 12, 1, 0, 0)]
    [InlineData("2026-12-01T10:30:00Z", 2026, 12, 1, 10, 30)]
    [InlineData("2026-12-01T10:30:00", 2026, 12, 1, 10, 30)]            // no zone: UTC
    [InlineData("2026-12-01T10:30:00+02:00", 2026, 12, 1, 8, 30)]       // an offset is converted
    public void Parse_ReadsAnIsoDateOrTime_AsUtc(string text, int y, int mo, int d, int h, int mi)
    {
        var parsed = TurnPullWindow.Parse(text, Now, "--since");

        Assert.Equal(new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc), parsed);
        Assert.Equal(DateTimeKind.Utc, parsed.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("yesterday")]
    [InlineData("24")]
    [InlineData("h24")]
    [InlineData("1.5h")]
    [InlineData("-3d")]
    [InlineData("999999d")]
    [InlineData("12x")]
    [InlineData("24H")]          // units are lowercase: "30M" must not quietly mean minutes
    [InlineData("30M")]
    [InlineData("12:30")]        // a bare time would take today's date from the machine's clock
    [InlineData("3.5")]
    [InlineData("1/2/3")]
    [InlineData("Dec 2026")]
    [InlineData("12/10/2026")]
    [InlineData("2026")]
    [InlineData("2026-12")]
    [InlineData("2026-12-01T10")]
    [InlineData("2026-12-01 10:30:00 PM")]
    [InlineData("2026-13-45")]
    public void Parse_RefusesAnythingElse_NamingTheOptionAndNotEchoingTheText(string text)
    {
        var error = Assert.Throws<InvalidOperationException>(() => TurnPullWindow.Parse(text, Now, "--since"));

        Assert.StartsWith("--since is not a time", error.Message);
        // The message gives its own examples (2026-12-01 ...), which are not the input echoed back.
        var withoutExamples = error.Message.Replace("2026-12-01T10:00:00Z", string.Empty).Replace("2026-12-01", string.Empty);
        if (text.Length > 2)
        {
            Assert.DoesNotContain(text, withoutExamples);
        }
    }

    [Fact]
    public void ResolveForPull_DefaultsToTheLast24Hours()
    {
        var (since, until) = TurnPullWindow.ResolveForPull(null, null, Now);

        Assert.Equal((Now.AddHours(-24), Now), (since, until));
    }

    [Fact]
    public void ResolveForPull_AStartAloneRunsToNow_AnEndAloneLooksBack24Hours()
    {
        Assert.Equal((Now.AddDays(-3), Now), TurnPullWindow.ResolveForPull("3d", null, Now));
        Assert.Equal((Now.AddHours(-36), Now.AddHours(-12)), TurnPullWindow.ResolveForPull(null, "12h", Now));
    }

    [Fact]
    public void ResolveForPull_AnEndInTheFuture_IsCutToNow()
    {
        var (since, until) = TurnPullWindow.ResolveForPull("2h", "2026-12-17", Now);

        Assert.Equal((Now.AddHours(-2), Now), (since, until));
    }

    [Theory]
    [InlineData("2026-12-10", "2026-12-10")]   // empty
    [InlineData("2026-12-11", "2026-12-10")]   // backwards
    public void ResolveForPull_AnEmptyOrBackwardsWindow_IsRefused(string since, string until) =>
        Assert.Contains("after its start", Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForPull(since, until, Now)).Message);

    [Fact]
    public void ResolveForPull_Exactly30Days_IsAllowed_MoreIsNot()
    {
        Assert.Equal((Now.AddDays(-30), Now), TurnPullWindow.ResolveForPull("30d", null, Now));
        Assert.Contains("longer than 30 days", Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForPull("31d", null, Now)).Message);
    }

    [Fact]
    public void ResolveForPull_AWindowThatStartsBeforeTheRetention_IsRefused_EvenIfShort()
    {
        var error = Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForPull("40d", "39d", Now));

        Assert.Contains("older than the vendor keeps", error.Message);
    }

    [Fact]
    public void Parse_AcceptsASpaceInsteadOfTheT_AndFractionsOfASecond()
    {
        Assert.Equal(new DateTime(2026, 12, 1, 10, 30, 5, DateTimeKind.Utc), TurnPullWindow.Parse("2026-12-01 10:30:05", Now, "--since"));
        Assert.Equal(new DateTime(2026, 12, 1, 10, 30, 5, 250, DateTimeKind.Utc), TurnPullWindow.Parse("2026-12-01T10:30:05.25Z", Now, "--since"));
    }

    [Fact]
    public void Validate_AStartOfExactlyThe30Days_StillPasses_WhenTheClockHasMovedOnSinceItWasMeasured()
    {
        var since = Now.AddDays(-30);

        TurnPullWindow.Validate(since, Now, Now.AddMilliseconds(5));      // the service's later reading of the clock
        TurnPullWindow.Validate(since, Now, Now.Add(TurnPullWindow.ClockGrace));
        Assert.Throws<InvalidOperationException>(() => TurnPullWindow.Validate(since, Now, Now.Add(TurnPullWindow.ClockGrace).AddSeconds(1)));
    }

    [Fact]
    public void Validate_TheRefusalOfAnOldStart_SuggestsAStartInsideTheLimit()
    {
        var error = Assert.Throws<InvalidOperationException>(() => TurnPullWindow.Validate(Now.AddDays(-31), Now.AddDays(-30), Now));

        Assert.Contains("for example 29d", error.Message);
    }

    [Fact]
    public void Validate_AppliesTheSameRulesToAnyCaller()
    {
        TurnPullWindow.Validate(Now.AddDays(-30), Now, Now);
        Assert.Throws<InvalidOperationException>(() => TurnPullWindow.Validate(Now, Now, Now));
        Assert.Throws<InvalidOperationException>(() => TurnPullWindow.Validate(Now.AddDays(-31), Now.AddDays(-1), Now));
        Assert.Throws<InvalidOperationException>(() => TurnPullWindow.Validate(Now.AddDays(-45), Now.AddDays(-20), Now));
    }

    [Fact]
    public void ADateAtTheStartOfTime_IsRefusedAsAWindow_NotACrash()
    {
        Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForQuery(null, "0001-01-01", Now));
        Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForPull(null, "0001-01-01", Now));
    }

    [Fact]
    public void ResolveForStored_NeedsBothEnds_AndAllowsAnyAge()
    {
        Assert.Contains("Both --since and --until", Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForStored("1d", null, Now)).Message);
        Assert.Contains("Both --since and --until", Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForStored(null, "1d", Now)).Message);

        var (since, until) = TurnPullWindow.ResolveForStored("2026-01-01", "2026-06-01", Now);   // far older than the vendor's logs: it is Meterist's own data

        Assert.Equal((new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc)), (since, until));
        Assert.Contains("after its start", Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForStored("2026-02-01", "2026-01-01", Now)).Message);
    }

    [Fact]
    public void ResolveForQuery_DefaultsTo24Hours_AllowsAnyAge_AndRefusesAnEmptyWindow()
    {
        Assert.Equal((Now.AddHours(-24), Now), TurnPullWindow.ResolveForQuery(null, null, Now));
        Assert.Equal((new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), Now), TurnPullWindow.ResolveForQuery("2026-01-01", null, Now));   // far beyond 30 days: stored data
        Assert.Equal((Now.AddDays(-100), Now.AddDays(-90)), TurnPullWindow.ResolveForQuery("100d", "90d", Now));
        Assert.Contains("after its start", Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForQuery("1d", "2d", Now)).Message);
        Assert.StartsWith("--until is not a time", Assert.Throws<InvalidOperationException>(() => TurnPullWindow.ResolveForQuery(null, "soon", Now)).Message);
    }
}
