using Meterist.Core.Models;
using Meterist.Core.Reporting;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Reporting;

/// <summary>
/// The reply-length indicator: only the reply's length is kept, turned into a rough token estimate, and compared with the output tokens of the
/// recorded model calls to say whether those calls could have written the answer.
/// </summary>
public class TurnReplyLengthTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AssistantTurnStep Call(int ordinal, string model, long output) => new()
    {
        Ordinal = ordinal, Kind = TurnStepKind.GenerateContent, Name = model, StartedAt = T0, DurationMs = 1000, InputTokens = 100, OutputTokens = output,
    };

    // reply: the reply's length in characters (4 characters are about one token); output: the output tokens of its one recorded call. By default the trace also holds a
    // search step (a turn with two steps, so not a thin trace); thin: true leaves the one model call alone. state: the vendor's answer state; null is a failed turn.
    private static AssistantTurn Turn(
        string trace, string logged, string ran, int? reply, long output = 500, TurnSelectionMode mode = TurnSelectionMode.Auto, bool traced = true, bool thin = false,
        string? state = "SUCCEEDED") => new()
    {
        TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = trace, AppId = "app-1", OccurredAt = T0, StartedAt = traced ? T0 : null, UserId = "ann@example.test",
        SelectionMode = mode, AuditModel = logged, AnswerState = state, ReplyCharCount = reply, Traced = traced, DurationMs = traced ? 10000 : null, CallCount = traced ? 1 : 0,
        InputTokens = traced ? 100 : 0, OutputTokens = traced ? output : 0,
        Steps = !traced ? [] : thin ? [Call(0, ran, output)] : [Call(0, ran, output), new AssistantTurnStep { Ordinal = 1, Kind = TurnStepKind.Search, Name = "search" }],
    };

    [Fact]
    public void TheReplyTokenEstimate_IsTheLengthDividedByFour_AndNullWhenUnknown()
    {
        Assert.Equal(250.0, Turn("t", "a", "a", 1000).ReplyTokenEstimate());
        Assert.Null(Turn("t", "a", "a", null).ReplyTokenEstimate());
        Assert.Equal(4.0, AssistantTurnExtensions.CharsPerToken);
    }

    [Fact]
    public void RecordedOutputCoversReply_IsTrueWhenTheCallsProducedAtLeastThatMany_FalseWhenFewer_NullWhenItCannotBeTold()
    {
        Assert.True(TurnDashboard.RecordedOutputCoversReply(Turn("1", "a", "a", reply: 2000, output: 500)));    // 500 tokens is exactly the estimate
        Assert.True(TurnDashboard.RecordedOutputCoversReply(Turn("2", "a", "a", reply: 400, output: 500)));
        Assert.False(TurnDashboard.RecordedOutputCoversReply(Turn("3", "a", "a", reply: 4000, output: 500)));   // the reply is about 1000 tokens
        Assert.Null(TurnDashboard.RecordedOutputCoversReply(Turn("4", "a", "a", reply: null)));                   // no reply length
        Assert.Null(TurnDashboard.RecordedOutputCoversReply(Turn("5", "a", "a", reply: 0)));                       // an empty reply says nothing
        Assert.Null(TurnDashboard.RecordedOutputCoversReply(Turn("6", "a", "a", reply: 4000, traced: false)));    // no recorded calls at all
    }

    [Fact]
    public void ATurnWhoseAnswerDidNotSucceed_IsLeftOutOfTheIndicator_WhateverItsReplyLength()
    {
        Assert.Null(TurnDashboard.RecordedOutputCoversReply(Turn("1", "a", "a", reply: 4000, output: 500, state: null)));          // a failed turn carries no answer state
        Assert.Null(TurnDashboard.RecordedOutputCoversReply(Turn("2", "a", "a", reply: 4000, output: 500, state: "FAILED")));
        Assert.False(TurnDashboard.RecordedOutputCoversReply(Turn("3", "a", "a", reply: 4000, output: 500, state: "succeeded")));   // the vendor's casing does not matter

        var d = TurnDashboard.Build(
        [
            Turn("4", "a", "a", 4000, 500, state: null),
            Turn("5", "a", "b", 4000, 500, state: null),
            Turn("6", "a", "a", 4000, 500),
        ]);

        Assert.Equal((1, 1), (d.Kpis.TurnsWithReplyLength, d.Kpis.RecordedBelowReply));
        Assert.Equal(1, Assert.Single(d.ReplyCoverage).Turns);

        var html = TurnReportRenderer.Render(Data(Turn("7", "a", "b", 4000, 500, state: null)));
        Assert.Contains("data-short=\"0\"", html);
        Assert.DoesNotContain("more than recorded", html);
    }

    [Fact]
    public void IsThinTrace_IsTrueOnlyForATraceWithOneStepThatIsAModelCall()
    {
        Assert.True(TurnDashboard.IsThinTrace(Turn("1", "a", "a", 4000, thin: true)));
        Assert.False(TurnDashboard.IsThinTrace(Turn("2", "a", "a", 4000)));                                   // a model call and a search
        Assert.False(TurnDashboard.IsThinTrace(Turn("3", "a", "a", 4000, traced: false)));                    // no trace is not a thin one
        var twoCalls = Turn("4", "a", "a", 4000, thin: true);
        twoCalls.Steps.Add(Call(1, "a", 100));
        Assert.False(TurnDashboard.IsThinTrace(twoCalls));
        var searchOnly = Turn("5", "a", "a", 4000);
        searchOnly.Steps.RemoveAt(0);
        Assert.False(TurnDashboard.IsThinTrace(searchOnly));                                                   // one step, but not a model call
    }

    [Fact]
    public void TheCoverageTable_LeavesThinTracesOut_ButTheHeadlineStillCountsThem_AndSaysHowManyThereAre()
    {
        var d = TurnDashboard.Build(
        [
            Turn("1", "flash", "pro", 8000, 600, thin: true),      // thin, below
            Turn("2", "flash", "pro", 8000, 600, thin: true),      // thin, below
            Turn("3", "flash", "pro", 8000, 6000, thin: true),     // thin, covers
            Turn("4", "flash", "pro", 8000, 600),                  // a full trace, below
            Turn("5", "flash", "flash", 2000, 800),                // a full trace, covers
        ]);

        Assert.Equal(2, d.ReplyCoverage.Count);
        Assert.Equal(1, d.ReplyCoverage.Single(r => r.RecordedModel == "pro").Turns);     // only the full trace
        Assert.Equal(3, d.ThinTraceTurnsLeftOut);
        Assert.Equal((5, 3, 3), (d.Kpis.TurnsWithReplyLength, d.Kpis.ThinTraces, d.Kpis.RecordedBelowReply));
        Assert.Equal(2, d.Kpis.ThinTracesBelowReply);
    }

    [Fact]
    public void TheReport_FlagsAThinTrace_OffersAFilterForThem_AndShowsTheTile()
    {
        var html = TurnReportRenderer.Render(Data(Turn("1", "flash", "pro", 8000, 600, thin: true), Turn("2", "flash", "pro", 8000, 600)));

        Assert.Contains("data-thin=\"1\"", html);
        Assert.Contains("data-thin=\"0\"", html);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(html, "<span class=\"thin-tag\"").Count);
        Assert.Contains(">thin trace</span>", html);
        Assert.Contains("<div class=\"kpi-label\">Thin traces</div>", html);
        Assert.Contains("1 of 2 turns with model-call data hold a single recorded step", html);
        Assert.Contains("2 of 2 with a reply length (estimate); 1 thin trace(s) among them", html);
        Assert.Contains("<input type=\"checkbox\" id=\"f-thin\"> Only thin traces (a single recorded step)", html);
        Assert.Contains("(!thinOnly.checked || d.thin === '1')", TurnReportAssets.Script);
        Assert.Contains("thinOnly.checked = false;", TurnReportAssets.Script);
        Assert.Contains("Thin traces are left out (1 turn(s) here).", html);
    }

    [Fact]
    public void WithNoThinTrace_TheReportHasNoThinTile_AndTheCoverageNoteNamesNoCount()
    {
        var html = TurnReportRenderer.Render(Data(Turn("1", "flash", "pro", 8000, 600)));

        Assert.DoesNotContain("<div class=\"kpi-label\">Thin traces</div>", html);
        Assert.DoesNotContain("<span class=\"thin-tag\"", html);
        Assert.Contains("Thin traces are left out. ", html);
        Assert.Contains("Turns whose answer did not succeed are not counted.", html);
    }

    [Fact]
    public void TheHeadline_CountsTheTurnsWithAReplyLength_AndTheOnesWhoseRecordedOutputIsBelowIt()
    {
        var d = TurnDashboard.Build(
        [
            Turn("1", "a", "a", 4000, 500),      // below
            Turn("2", "a", "a", 4000, 5000),     // covers
            Turn("3", "a", "a", null),           // unknown
            Turn("4", "a", "a", 4000, traced: false),   // no recorded calls
        ]);

        Assert.Equal((2, 1), (d.Kpis.TurnsWithReplyLength, d.Kpis.RecordedBelowReply));
    }

    [Fact]
    public void TheCoverageTable_GroupsAutoTurnsByAuditLogModelAndRecordedModel_WithTheShareAndMedianRatio()
    {
        var d = TurnDashboard.Build(
        [
            Turn("1", "flash", "pro", 8000, 600),           // reply about 2000 tokens: 0.30
            Turn("2", "flash", "pro", 8000, 1000),          // 0.50
            Turn("3", "flash", "pro", 8000, 4000),          // 2.00, covers
            Turn("4", "flash", "flash", 2000, 800),         // 1.60, covers
            Turn("5", "pro", "pro", 4000, 500, TurnSelectionMode.Explicit),   // not Auto: left out
            Turn("6", "flash", "pro", null),                 // no reply length: left out
        ]);

        var differing = Assert.Single(d.ReplyCoverage, r => r is { AuditModel: "flash", RecordedModel: "pro" });
        Assert.Equal(3, differing.Turns);
        Assert.Equal(1.0 / 3, differing.CoveredShare, 3);
        Assert.Equal(0.5, differing.MedianRatio, 3);
        Assert.False(differing.SameModel);

        var same = Assert.Single(d.ReplyCoverage, r => r is { AuditModel: "flash", RecordedModel: "flash" });
        Assert.Equal((1, 1.0, true), (same.Turns, same.CoveredShare, same.SameModel));
        Assert.Equal(2, d.ReplyCoverage.Count);                    // nothing for Explicit, nothing without a reply length
        Assert.Equal("flash", d.ReplyCoverage[0].AuditModel);      // most turns first
    }

    [Fact]
    public void ATurnWithSeveralRecordedModels_OrNoAuditModel_IsNotInTheCoverageTable()
    {
        var d = TurnDashboard.Build(
        [
            Turn("1", "flash", "pro", 8000, 600),
            Turn("2", null!, "pro", 8000, 600),
        ]);

        Assert.Single(d.ReplyCoverage);   // only the one with an audit-log model; the second is not comparable
    }

    // ---- the page ----

    private static TurnReportData Data(params AssistantTurn[] turns) => new()
    {
        TenantId = "t1", VendorName = "Gemini Enterprise", Since = T0, Until = T0.AddDays(1), Turns = turns, GeneratedAt = T0,
    };

    [Fact]
    public void TheDashboard_ShowsTheTileAndTheTable_WhenThereAreReplyLengths_AndTheNoteSaysItIsAnEstimate()
    {
        var html = TurnReportRenderer.Render(Data(
            Turn("1", "flash", "pro", 8000, 600),
            Turn("2", "flash", "pro", 8000, 6000)));

        Assert.Contains("Turns whose recorded output is below the reply&#39;s size", html);   // the tile label is encoded
        Assert.Contains("1 of 2 with a reply length (estimate)", html);
        Assert.Contains("Could the recorded calls have written the reply?", html);
        Assert.Contains("<td>no</td><td class=\"figure tabular\">2</td><td class=\"figure tabular\">50%</td>", html);
        Assert.Contains("divided by 4, an estimate of its tokens", html);
        Assert.Contains("Only the reply's length is kept, never its text.", html);
    }

    [Fact]
    public void TheDashboard_HasNoTileOrTable_WhenNoTurnHasAReplyLength()
    {
        var html = TurnReportRenderer.Render(Data(Turn("1", "flash", "pro", null)));

        Assert.DoesNotContain("below the reply's size</div>", html);
        Assert.DoesNotContain("Could the recorded calls have written the reply?", html);
    }

    [Fact]
    public void TheCoverageTable_EncodesModelNames()
    {
        var html = TurnReportRenderer.Render(Data(Turn("1", "<b>x</b>", "<i>y</i>", 8000, 600)));

        Assert.DoesNotContain("<b>x</b>", html);
        Assert.DoesNotContain("<i>y</i>", html);
        Assert.Contains("&lt;b&gt;x&lt;/b&gt;", html);
    }

    [Fact]
    public void TheTurnRow_ShowsTheReplyEstimate_AndFlagsAndMarksTheTurnWhoseRecordedOutputIsBelowIt()
    {
        var below = TurnReportRenderer.Render(Data(Turn("1", "flash", "pro", 6000, 800)));
        var covers = TurnReportRenderer.Render(Data(Turn("2", "flash", "pro", 400, 800)));
        var unknown = TurnReportRenderer.Render(Data(Turn("3", "flash", "pro", null, 800)));

        Assert.Contains("class=\"short\"", below);
        Assert.Contains("reply ≈ 1,500 tok · more than recorded", below);
        Assert.Contains("data-short=\"1\"", below);
        Assert.Contains("reply ≈ 100 tok</span>", covers);
        Assert.Contains("data-short=\"0\"", covers);
        Assert.DoesNotContain("more than recorded", covers);
        Assert.DoesNotContain("reply ≈", unknown);
        Assert.Contains("data-short=\"0\"", unknown);
    }

    [Fact]
    public void TheFilterBar_HasTheBelowTheReplyCheckbox_AndTheScriptFiltersAndClearsIt()
    {
        var html = TurnReportRenderer.Render(Data(Turn("1", "flash", "pro", 6000, 800)));

        Assert.Contains("<input type=\"checkbox\" id=\"f-short\"> Only turns whose recorded output is below the reply's size", html);
        Assert.Contains("(!shortOnly.checked || d.short === '1')", TurnReportAssets.Script);
        Assert.Contains("shortOnly.checked = false;", TurnReportAssets.Script);
    }

    [Fact]
    public void TheBanner_StillSaysResponsesAreNotStored_AndNowThatOnlyTheirLengthIs()
    {
        var html = TurnReportRenderer.Render(Data(Turn("1", "flash", "pro", 6000, 800)));

        Assert.Contains("Responses are never stored by Meterist (only their length", html);
    }

    // ---- merge and CSV ----

    [Fact]
    public void AReadThatLacksTheReplyLength_NeverErasesAKnownOne_AndOneThatHasItFillsItIn()
    {
        var known = Turn("1", "a", "a", 4000);
        var lacking = Turn("1", "a", "a", null);

        Assert.Equal(4000, TurnMerger.Merge(known, lacking).ReplyCharCount);
        Assert.Equal(4000, TurnMerger.Merge(lacking, known).ReplyCharCount);
        Assert.False(TurnMerger.AreSame(known, lacking));
        Assert.True(TurnMerger.AreSame(known, Turn("1", "a", "a", 4000)));
    }

    [Fact]
    public void TheCsv_HasReplyChars_AfterPromptChars_BlankWhenUnknown()
    {
        using var writer = new StringWriter();
        TurnCsvWriter.Write(writer, [Turn("1", "a", "a", 4000), Turn("2", "a", "a", null)], new TurnCsvOptions());
        var lines = writer.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var header = lines[0].Split(',');
        var reply = Array.IndexOf(header, "reply_chars");

        Assert.Equal(Array.IndexOf(header, "prompt_chars") + 1, reply);
        Assert.Equal("4000", lines[1].Split(',')[reply]);
        Assert.Equal(string.Empty, lines[2].Split(',')[reply]);
    }
}
