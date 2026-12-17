using Meterist.Vendors.GeminiEnterprise;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

/// <summary>The console links from a stored turn to its raw records. The URL forms are unverified against a real console; these tests pin what is built.</summary>
public class GeminiConsoleLinksTests
{
    private static readonly DateTime T = new(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void TraceUrl_NamesTheTraceAndTheProject()
    {
        Assert.Equal(
            "https://console.cloud.google.com/traces/explorer;traceId=abc123?project=proj-1",
            GeminiConsoleLinks.TraceUrl("proj-1", "abc123"));
    }

    [Theory]
    [InlineData(null, "abc")]
    [InlineData("proj-1", null)]
    [InlineData("proj 1", "abc")]
    [InlineData("proj-1", "a/b")]
    [InlineData("proj-1", "ab?x=1")]
    [InlineData("p\"q", "abc")]
    public void TraceUrl_GivesNoLinkRatherThanAMalformedOne(string? project, string? trace) =>
        Assert.Null(GeminiConsoleLinks.TraceUrl(project, trace));

    [Fact]
    public void LogEntryUrl_QueriesTheEntryIdInAWindowAroundItsTime_AndEncodesEveryPart()
    {
        var url = GeminiConsoleLinks.LogEntryUrl("proj-1", "ins-123", T)!;

        Assert.StartsWith("https://console.cloud.google.com/logs/query;query=", url);
        Assert.Contains(Uri.EscapeDataString("insertId=\"ins-123\""), url);
        Assert.Contains(";timeRange=" + Uri.EscapeDataString("2026-12-01T09:30:00Z/2026-12-01T11:30:00Z"), url);
        Assert.EndsWith("?project=proj-1", url);
        Assert.DoesNotContain("\"", url);
        Assert.DoesNotContain(" ", url);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has\"quote")]
    [InlineData("has\\backslash")]
    [InlineData("ctl\nchar")]
    public void LogEntryUrl_WithoutAUsableEntryId_GivesNoLink(string? insertId) =>
        Assert.Null(GeminiConsoleLinks.LogEntryUrl("proj-1", insertId, T));

    [Fact]
    public void LogEntryUrl_ABadProjectOrAnOverLongId_GivesNoLink()
    {
        Assert.Null(GeminiConsoleLinks.LogEntryUrl("p q", "ins-1", T));
        Assert.Null(GeminiConsoleLinks.LogEntryUrl(null, "ins-1", T));
        Assert.Null(GeminiConsoleLinks.LogEntryUrl("proj-1", new string('i', 129), T));
    }
}
