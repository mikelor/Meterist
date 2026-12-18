using Meterist.Core.Models;
using Meterist.Core.Reporting;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Reporting;

public class TurnCsvWriterTests
{
    private const string PromptSentinel = "SENTINEL-PROMPT-DO-NOT-LEAK";
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, 123, DateTimeKind.Utc);

    private static AssistantTurn Turn(string trace = "trace-1", string? prompt = "synthetic prompt", bool traced = true, string user = "ann@example.test") => new()
    {
        TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = trace, AppId = "app-1", OccurredAt = T0, UserId = user,
        SelectionMode = TurnSelectionMode.Auto, AuditModel = "model-audit", AnswerState = "SUCCEEDED", RunLabel = "run-1", SessionId = "sess-1",
        PromptText = prompt, PromptCharCount = prompt?.Length ?? 0, Traced = traced, DurationMs = traced ? 9000 : null,
        CallCount = traced ? 2 : 0, InputTokens = traced ? 300 : 0, OutputTokens = traced ? 30 : 0,
        Steps = traced
            ?
            [
                new AssistantTurnStep { Ordinal = 1, Kind = TurnStepKind.ExecuteTool, Name = "execute_tool lookup" },
                new AssistantTurnStep { Ordinal = 0, Kind = TurnStepKind.GenerateContent, Name = "model-a" },
                new AssistantTurnStep { Ordinal = 2, Kind = TurnStepKind.GenerateContent, Name = "model-b" },
            ]
            : [],
    };

    private static (string Text, int Count) Write(IEnumerable<AssistantTurn> turns, TurnCsvOptions? options = null)
    {
        var writer = new StringWriter();
        var count = TurnCsvWriter.Write(writer, turns, options ?? new TurnCsvOptions());
        return (writer.ToString(), count);
    }

    [Fact]
    public void Write_HasTheHeaderThenOneRowPerTurn_WithCrLfLineEndings()
    {
        var (text, count) = Write([Turn("a"), Turn("b")]);

        var lines = text.Split("\r\n", StringSplitOptions.None);
        Assert.Equal(2, count);
        Assert.Equal(string.Join(',', TurnCsvWriter.Header), lines[0]);
        Assert.Equal(4, lines.Length);   // header, two rows, and the empty piece after the last terminator
        Assert.Equal(string.Empty, lines[^1]);
        Assert.DoesNotContain("\n", text.Replace("\r\n", string.Empty));
    }

    [Fact]
    public void Write_AFullyTracedTurn_FillsEveryColumn()
    {
        var (text, _) = Write([Turn()], new TurnCsvOptions { TraceLink = t => "https://x.test/t/" + t.TraceId, LogLink = _ => "https://x.test/l" });

        var row = text.Split("\r\n")[1].Split(',');
        Assert.Equal(TurnCsvWriter.Header.Count, row.Length);
        Assert.Equal("2026-12-01T10:00:00.123Z", row[0]);
        Assert.Equal(["trace-1", "ann@example.test", "Auto", string.Empty, "model-audit", "SUCCEEDED", "run-1", "true", "2", "300", "30", "9000"], row[1..13]);
        Assert.Equal("model-a > model-b", row[13]);                                                            // ordered by step position, model calls only
        Assert.Equal("GenerateContent:model-a | ExecuteTool:execute_tool lookup | GenerateContent:model-b", row[14]);
        Assert.Equal(["sess-1", string.Empty, string.Empty, "16", string.Empty, "synthetic prompt", "https://x.test/t/trace-1", "https://x.test/l"], row[15..]);   // no conversation id, finish reasons or reply length reported   // no conversation id or finish reasons reported
    }

    [Fact]
    public void Write_AnUntracedTurn_HasBlankCallsAndTokens_NotZeros()
    {
        var (text, _) = Write([Turn(traced: false)]);

        var row = text.Split("\r\n")[1].Split(',');
        Assert.Equal("false", row[8]);
        Assert.Equal([string.Empty, string.Empty, string.Empty, string.Empty], row[9..13]);
        Assert.Equal(string.Empty, row[13]);   // no model chain
    }

    [Fact]
    public void Write_WithoutPrompts_LeavesThePromptColumnEmpty_ForEveryTurn_AndTheTextNowhereElse()
    {
        var (text, _) = Write([Turn(prompt: PromptSentinel)], new TurnCsvOptions { IncludePrompts = false });

        Assert.DoesNotContain(PromptSentinel, text, StringComparison.Ordinal);
        Assert.Contains("," + PromptSentinel.Length + ",", text);   // its length is still shown: that is not the text
    }

    [Fact]
    public void Write_WithPrompts_IncludesTheTextOnlyInThePromptColumn()
    {
        var (text, _) = Write([Turn(prompt: PromptSentinel)]);

        Assert.Equal(1, text.Split(PromptSentinel).Length - 1);
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line1\nline2", "\"line1\nline2\"")]
    [InlineData("line1\r\nline2", "\"line1\r\nline2\"")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Cell_EscapesAsCsvRequires(string? input, string expected) => Assert.Equal(expected, TurnCsvWriter.Cell(input));

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-2", "'-2")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tindented", "'\tindented")]
    [InlineData("=HYPERLINK(\"http://evil.test\",\"x\")", "\"'=HYPERLINK(\"\"http://evil.test\"\",\"\"x\"\")\"")]
    [InlineData("safe=not at start", "safe=not at start")]
    public void Cell_NeutralisesAnythingASpreadsheetWouldReadAsAFormula(string input, string expected) =>
        Assert.Equal(expected, TurnCsvWriter.Cell(input));

    [Fact]
    public void Write_APromptThatIsAFormula_IsNeutralisedInTheFile()
    {
        var (text, _) = Write([Turn(prompt: "=cmd|' /C calc'!A0")]);

        Assert.Contains("'=cmd|' /C calc'!A0", text);
        Assert.DoesNotContain(",=cmd", text);
    }

    [Fact]
    public void Write_AUserOrRunLabelThatStartsWithASymbol_IsNeutralisedToo()
    {
        var turn = Turn(user: "-odd@example.test");

        var (text, _) = Write([turn]);

        Assert.Contains(",'-odd@example.test,", text);
    }

    [Fact]
    public void Write_CountsAreWrittenAsPlainNumbers_AndAnOddNumericCellIsStillNeutralised()
    {
        var odd = new AssistantTurn
        {
            TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = "t", AppId = "a", OccurredAt = T0, UserId = "u",
            Traced = true, CallCount = 3, InputTokens = 1234567, OutputTokens = 8, DurationMs = -5,
        };

        var row = Write([odd]).Text.Split("\r\n")[1].Split(',');

        Assert.Equal(["3", "1234567", "8"], row[9..12]);
        Assert.Equal("'-5", row[12]);   // a negative duration is not a plain count, so it is escaped like any other cell
    }

    [Fact]
    public void Write_NoTurns_IsJustTheHeader()
    {
        var (text, count) = Write([]);

        Assert.Equal(0, count);
        Assert.Equal(string.Join(',', TurnCsvWriter.Header) + "\r\n", text);
    }

    [Fact]
    public void ModelChainAndStepList_AreInStepOrder_AndEmptyWithoutATrace()
    {
        Assert.Equal("model-a > model-b", Turn().ModelChain());
        Assert.Equal("GenerateContent:model-a | ExecuteTool:execute_tool lookup | GenerateContent:model-b", Turn().StepList());
        Assert.Equal(string.Empty, Turn(traced: false).ModelChain());
        Assert.Equal(string.Empty, Turn(traced: false).StepList());
    }
}
