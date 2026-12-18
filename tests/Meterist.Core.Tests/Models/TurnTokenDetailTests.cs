using Meterist.Core.Models;
using Meterist.Core.Reporting;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Models;

/// <summary>
/// Cache-read and reasoning tokens of a model call: summed per turn only over the calls that reported them, kept apart from the in and
/// out figures, shown in the report and the CSV only when reported, and part of what makes two reads of a turn different.
/// </summary>
public class TurnTokenDetailTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AssistantTurnStep Call(int ordinal, long input, long output, long? cache = null, long? reasoning = null) => new()
    {
        Ordinal = ordinal, Kind = TurnStepKind.GenerateContent, Name = "model-a", InputTokens = input, OutputTokens = output,
        CacheReadInputTokens = cache, ReasoningOutputTokens = reasoning,
    };

    private static AssistantTurn Turn(bool traced = true, params AssistantTurnStep[] steps) => new()
    {
        TenantId = "t1", VendorId = VendorCatalog.GeminiEnterprise.Id, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "ann@example.test",
        Traced = traced, CallCount = steps.Length, InputTokens = steps.Sum(s => s.InputTokens ?? 0), OutputTokens = steps.Sum(s => s.OutputTokens ?? 0), Steps = [.. steps],
    };

    [Fact]
    public void TheTurnTotals_SumOnlyTheCallsThatReported_AndAreNullWhenNoneDid()
    {
        var mixed = Turn(steps: [Call(0, 100, 10, cache: 60, reasoning: 4), Call(1, 200, 20), Call(2, 300, 30, cache: 40)]);
        var none = Turn(steps: [Call(0, 100, 10), Call(1, 200, 20)]);
        var zero = Turn(steps: [Call(0, 100, 10, cache: 0, reasoning: 0)]);

        Assert.Equal(100, mixed.CacheReadInputTokens());
        Assert.Equal(4, mixed.ReasoningOutputTokens());
        Assert.Null(none.CacheReadInputTokens());       // unknown, not 0
        Assert.Null(none.ReasoningOutputTokens());
        Assert.Equal(0, zero.CacheReadInputTokens());   // a reported zero is a zero
    }

    [Fact]
    public void ToolSteps_AreNotCounted()
    {
        var turn = Turn(steps: [Call(0, 1, 1, cache: 5), new AssistantTurnStep { Ordinal = 1, Kind = TurnStepKind.ExecuteTool, Name = "t", CacheReadInputTokens = 999 }]);

        Assert.Equal(5, turn.CacheReadInputTokens());
    }

    [Fact]
    public void TwoReadsThatDifferOnlyInTheNewFields_AreDifferent_SoTheStoredTurnIsFilledIn()
    {
        var before = Turn(steps: [Call(0, 100, 10), Call(1, 200, 20)]);
        var after = Turn(steps: [Call(0, 100, 10, cache: 60), Call(1, 200, 20, reasoning: 7)]);

        Assert.False(TurnMerger.StepsAreSame(before.Steps, after.Steps));
        Assert.False(TurnMerger.AreSame(before, after));

        var merged = TurnMerger.Merge(before, after);

        Assert.Equal(60, merged.Steps[0].CacheReadInputTokens);
        Assert.Equal(7, merged.Steps[1].ReasoningOutputTokens);
        Assert.True(TurnMerger.AreSame(after, merged));
    }

    [Fact]
    public void ARepeatOfTheSameRead_IsUnchanged()
    {
        var a = Turn(steps: [Call(0, 100, 10, cache: 60, reasoning: 2)]);
        var b = Turn(steps: [Call(0, 100, 10, cache: 60, reasoning: 2)]);

        Assert.True(TurnMerger.AreSame(a, b));
    }

    [Fact]
    public void TheCsv_HasTheTwoColumns_BlankWhenNotReported_AndWhenThereIsNoTrace()
    {
        var reported = Turn(steps: [Call(0, 100, 10, cache: 60, reasoning: 4)]);
        var notReported = Turn(steps: [Call(0, 100, 10)]);
        var untraced = Turn(traced: false);

        var csv = WriteCsv(reported, notReported, untraced);
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var header = lines[0].Split(',');
        var cache = Array.IndexOf(header, "cache_read_input_tokens");
        var reasoning = Array.IndexOf(header, "reasoning_output_tokens");

        Assert.True(cache > 0);
        Assert.Equal(Array.IndexOf(header, "output_tokens") + 1, cache);
        Assert.Equal(cache + 1, reasoning);
        Assert.Equal(["60", "4"], [lines[1].Split(',')[cache], lines[1].Split(',')[reasoning]]);
        Assert.Equal(["", ""], [lines[2].Split(',')[cache], lines[2].Split(',')[reasoning]]);
        Assert.Equal(["", ""], [lines[3].Split(',')[cache], lines[3].Split(',')[reasoning]]);
    }

    [Fact]
    public void TheReport_ShowsCachedAndReasoningTokensWhenReported_ApartFromInAndOut()
    {
        var html = TurnReportRenderer.Render(Data(Turn(steps: [Call(0, 1200, 80, cache: 900, reasoning: 30), Call(1, 2000, 300, cache: 100)])));

        Assert.Contains("model-a <span class=\"muted-dash\">(1,200/80, cached 900, reasoning 30)</span>", html);
        Assert.Contains("model-a <span class=\"muted-dash\">(2,000/300, cached 100)</span>", html);
        Assert.Contains("3,200 / 380<br><span class=\"muted-dash\">cached in 1,000 · reasoning out 30</span>", html);   // in / out are not changed by them
    }

    [Fact]
    public void TheReport_ShowsNothingExtra_WhenNeitherIsReported()
    {
        var html = TurnReportRenderer.Render(Data(Turn(steps: [Call(0, 1200, 80)])));

        Assert.Contains("model-a <span class=\"muted-dash\">(1,200/80)</span>", html);
        Assert.DoesNotContain("cached in", html);
        Assert.DoesNotContain(", cached", html);
        Assert.DoesNotContain("reasoning out", html);
        Assert.DoesNotContain(", reasoning", html);
    }

    private static TurnReportData Data(params AssistantTurn[] turns) => new()
    {
        TenantId = "t1", VendorName = "Gemini Enterprise", Since = T0, Until = T0.AddDays(1), Turns = turns, GeneratedAt = T0,
    };

    private static string WriteCsv(params AssistantTurn[] turns)
    {
        using var writer = new StringWriter();
        TurnCsvWriter.Write(writer, turns, new TurnCsvOptions());
        return writer.ToString();
    }
}
