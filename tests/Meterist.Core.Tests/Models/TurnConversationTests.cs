using Meterist.Core.Models;
using Meterist.Core.Reporting;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Models;

/// <summary>
/// The conversation id of a turn and the finish reason of a model call: how they are summarised, merged, written to the CSV and shown in
/// the evaluator report (conversations numbered per user, a call's end shown only when it did not simply stop).
/// </summary>
public class TurnConversationTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AssistantTurnStep Call(int ordinal, string? finish = null) => new()
    {
        Ordinal = ordinal, Kind = TurnStepKind.GenerateContent, Name = "model-a", InputTokens = 10, OutputTokens = 1, FinishReason = finish,
    };

    private static AssistantTurn Turn(string trace = "t-1", string? conversation = null, int minute = 0, string user = "ann@example.test", params AssistantTurnStep[] steps) => new()
    {
        TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = trace, AppId = "app-1", OccurredAt = T0.AddMinutes(minute), UserId = user,
        ConversationId = conversation, Traced = steps.Length > 0, CallCount = steps.Length, InputTokens = steps.Length * 10L, OutputTokens = steps.Length, Steps = [.. steps],
    };

    [Fact]
    public void FinishReasons_AreListedInCallOrder_AMissingOneIsADash_AndNoneAtAllIsEmpty()
    {
        Assert.Equal("stop|-|length", Turn(steps: [Call(0, "stop"), Call(1), Call(2, "length")]).FinishReasons());
        Assert.Equal(string.Empty, Turn(steps: [Call(0), Call(1)]).FinishReasons());
        Assert.Equal(string.Empty, Turn().FinishReasons());
    }

    [Fact]
    public void AMergeKeepsAKnownConversationId_AndAReReadThatAddsOneFillsItIn()
    {
        var before = Turn(steps: [Call(0, "stop")]);
        var with = Turn(conversation: "conv-1", steps: [Call(0, "stop")]);
        var without = Turn(steps: [Call(0, "stop")]);

        Assert.False(TurnMerger.AreSame(before, with));
        Assert.Equal("conv-1", TurnMerger.Merge(before, with).ConversationId);
        Assert.Equal("conv-1", TurnMerger.Merge(with, without).ConversationId);   // an untraced or id-less read never erases it
    }

    [Fact]
    public void AReReadThatAddsAFinishReason_IsADifferentRead_SoTheStoredTurnIsUpdated()
    {
        var before = Turn(steps: [Call(0)]);
        var after = Turn(steps: [Call(0, "stop")]);

        Assert.False(TurnMerger.StepsAreSame(before.Steps, after.Steps));
        Assert.Equal("stop", TurnMerger.Merge(before, after).Steps[0].FinishReason);
    }

    [Fact]
    public void TheCsv_HasConversationIdAndFinishReasons_AfterTheSessionId()
    {
        using var writer = new StringWriter();
        TurnCsvWriter.Write(writer, [Turn(conversation: "conv-1", steps: [Call(0, "stop"), Call(1, "length")])], new TurnCsvOptions());
        var lines = writer.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var header = lines[0].Split(',');
        var row = lines[1].Split(',');

        var session = Array.IndexOf(header, "session_id");
        Assert.Equal("conversation_id", header[session + 1]);
        Assert.Equal("finish_reasons", header[session + 2]);
        Assert.Equal("conv-1", row[session + 1]);
        Assert.Equal("stop|length", row[session + 2]);
    }

    private static TurnReportData Data(params AssistantTurn[] turns) => new()
    {
        TenantId = "t1", VendorName = "Gemini Enterprise", Since = T0, Until = T0.AddDays(1), Turns = turns, GeneratedAt = T0,
    };

    [Fact]
    public void TheReport_NumbersEachUsersConversations_ByFirstTurn_AndShowsTheFullIdOnHover()
    {
        var html = TurnReportRenderer.Render(Data(
            Turn("a1", "conv-late", minute: 30, steps: [Call(0)]),
            Turn("a2", "conv-early", minute: 5, steps: [Call(0)]),
            Turn("a3", "conv-early", minute: 6, steps: [Call(0)]),
            Turn("b1", "conv-early", minute: 7, user: "bob@example.test", steps: [Call(0)])));   // another user's numbering starts again

        Assert.Contains("ann@example.test</b> &mdash; <span class=\"g-stats\">3 turn(s) on 1 day(s) in 2 conversation(s)", html);
        Assert.Contains("bob@example.test</b> &mdash; <span class=\"g-stats\">1 turn(s) on 1 day(s) in 1 conversation(s)", html);
        Assert.Contains("<td title=\"conv-early\">C1</td>", html);
        Assert.Contains("<td title=\"conv-late\">C2</td>", html);
        Assert.Equal(3, CountOf(html, "<td title=\"conv-early\">C1</td>"));   // two of ann's turns and bob's one
    }

    [Fact]
    public void TheReport_ATurnWithNoConversationShowsADash_AndSaysNothingAboutConversations()
    {
        var html = TurnReportRenderer.Render(Data(Turn(steps: [Call(0)])));

        Assert.DoesNotContain("day(s) in ", html);   // no heading names conversations
        Assert.Contains("<td><span class=\"muted-dash\">-</span></td>", html);
    }

    [Fact]
    public void TheReport_ShowsHowACallEnded_OnlyWhenItDidNotSimplyStop_AndEncodesIt()
    {
        var html = TurnReportRenderer.Render(Data(Turn(steps: [Call(0, "stop"), Call(1, "length"), Call(2, "STOP"), Call(3, "<b>x</b>")])));

        Assert.Contains("(10/1, ended: length)", html);
        Assert.Equal(1, CountOf(html, "ended: length"));
        Assert.DoesNotContain("ended: stop", html);
        Assert.DoesNotContain("ended: STOP", html);
        Assert.DoesNotContain("<b>x</b>", html);
        Assert.Contains("ended: &lt;b&gt;x&lt;/b&gt;", html);
    }

    [Fact]
    public void TheConversationIdIsEncodedInTheHoverText()
    {
        var html = TurnReportRenderer.Render(Data(Turn(conversation: "x\" onmouseover=\"alert(1)", steps: [Call(0)])));

        Assert.DoesNotContain("\" onmouseover=\"", html);
        Assert.Contains("&quot; onmouseover=&quot;alert(1)", html);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
