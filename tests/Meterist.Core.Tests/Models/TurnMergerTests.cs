using Meterist.Core.Models;
using Meterist.Core.Vendors;

namespace Meterist.Core.Tests.Models;

public class TurnMergerTests
{
    private static readonly Guid Vendor = VendorCatalog.GeminiEnterprise.Id;
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AssistantTurnStep Call(int ordinal, string model, long input, long output) =>
        new() { Ordinal = ordinal, Kind = TurnStepKind.GenerateContent, Name = model, StartedAt = T0, DurationMs = 100, InputTokens = input, OutputTokens = output };

    private static AssistantTurn Traced(params AssistantTurnStep[] steps) => new()
    {
        TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "user-1",
        SelectionMode = TurnSelectionMode.Auto, AuditModel = "model-audit", Traced = true, StartedAt = T0, DurationMs = 900,
        CallCount = steps.Count(s => s.Kind == TurnStepKind.GenerateContent),
        InputTokens = steps.Sum(s => s.InputTokens ?? 0), OutputTokens = steps.Sum(s => s.OutputTokens ?? 0),
        PromptText = "synthetic prompt alpha", PromptCharCount = 22, Steps = [.. steps],
    };

    private static AssistantTurn Untraced() => new()
    {
        TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "user-1",
        SelectionMode = TurnSelectionMode.Auto, AuditModel = "model-audit",
    };

    [Fact]
    public void AnUntracedReadNeverErasesAStoredTrace()
    {
        var stored = Traced(Call(0, "m-a", 100, 10), Call(1, "m-b", 200, 20));

        var merged = TurnMerger.Merge(stored, Untraced());

        Assert.True(merged.Traced);
        Assert.Equal(2, merged.Steps.Count);
        Assert.Equal(2, merged.CallCount);
        Assert.Equal(300, merged.InputTokens);
        Assert.Equal(900, merged.DurationMs);
    }

    [Fact]
    public void ALaterTracedReadFillsInAnUntracedTurn()
    {
        var merged = TurnMerger.Merge(Untraced(), Traced(Call(0, "m-a", 100, 10)));

        Assert.True(merged.Traced);
        Assert.Single(merged.Steps);
        Assert.Equal(100, merged.InputTokens);
    }

    [Fact]
    public void AReadWithFewerStepsDoesNotReplaceTheStoredSteps()
    {
        var stored = Traced(Call(0, "m-a", 100, 10), Call(1, "m-b", 200, 20));
        var thinner = Traced(Call(0, "m-a", 100, 10));

        var merged = TurnMerger.Merge(stored, thinner);

        Assert.Equal(2, merged.Steps.Count);
        Assert.Equal(300, merged.InputTokens);
    }

    [Fact]
    public void AReadWithAsManyOrMoreStepsReplacesTheStoredSteps()
    {
        var stored = Traced(Call(0, "m-a", 100, 10));
        var same = Traced(Call(0, "m-a", 150, 15));
        var more = Traced(Call(0, "m-a", 150, 15), Call(1, "m-b", 50, 5));

        Assert.Equal(150, TurnMerger.Merge(stored, same).InputTokens);
        var merged = TurnMerger.Merge(stored, more);
        Assert.Equal(2, merged.Steps.Count);
        Assert.Equal(200, merged.InputTokens);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ANullEmptyOrBlankPromptNeverErasesAStoredPrompt(string? incomingText)
    {
        var stored = Traced(Call(0, "m-a", 100, 10));
        var incoming = Traced(Call(0, "m-a", 100, 10));
        var read = new AssistantTurn
        {
            TenantId = incoming.TenantId, VendorId = incoming.VendorId, TraceId = incoming.TraceId, AppId = incoming.AppId,
            OccurredAt = incoming.OccurredAt, UserId = incoming.UserId, PromptText = incomingText, PromptCharCount = 0,
            Traced = true, Steps = [.. incoming.Steps], CallCount = 1,
        };

        var merged = TurnMerger.Merge(stored, read);

        Assert.Equal("synthetic prompt alpha", merged.PromptText);
        Assert.Equal(22, merged.PromptCharCount);
    }

    [Fact]
    public void NewPromptTextReplacesTheStoredText()
    {
        var stored = Traced(Call(0, "m-a", 1, 1));
        var read = Traced(Call(0, "m-a", 1, 1));
        var changed = new AssistantTurn
        {
            TenantId = read.TenantId, VendorId = read.VendorId, TraceId = read.TraceId, AppId = read.AppId, OccurredAt = read.OccurredAt,
            UserId = read.UserId, PromptText = "synthetic prompt beta", PromptCharCount = 21, Traced = true, Steps = [.. read.Steps],
        };

        Assert.Equal("synthetic prompt beta", TurnMerger.Merge(stored, changed).PromptText);
    }

    [Fact]
    public void AKnownModeModelAndLabelAreNotReplacedByAnUnknownOrEmptyOne()
    {
        var stored = new AssistantTurn
        {
            TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "user-1",
            SelectionMode = TurnSelectionMode.Explicit, RequestedModel = "m-req", AuditModel = "m-audit", AnswerState = "SUCCEEDED",
            UserEmail = "a@example.test", SessionId = "s-1", LogInsertId = "ins-1", RunLabel = "run-1",
        };
        var blank = new AssistantTurn
        {
            TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "user-1",
            SelectionMode = TurnSelectionMode.Unknown,
        };

        var merged = TurnMerger.Merge(stored, blank);

        Assert.Equal(TurnSelectionMode.Explicit, merged.SelectionMode);
        Assert.Equal("m-req", merged.RequestedModel);
        Assert.Equal("m-audit", merged.AuditModel);
        Assert.Equal("SUCCEEDED", merged.AnswerState);
        Assert.Equal("a@example.test", merged.UserEmail);
        Assert.Equal("s-1", merged.SessionId);
        Assert.Equal("ins-1", merged.LogInsertId);
        Assert.Equal("run-1", merged.RunLabel);
    }

    [Fact]
    public void AnEvaluatorsNewRunLabelReplacesTheOldOne()
    {
        var stored = new AssistantTurn
        {
            TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "user-1", RunLabel = "run-1",
        };
        var read = new AssistantTurn
        {
            TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "user-1", RunLabel = "run-2",
        };

        Assert.Equal("run-2", TurnMerger.Merge(stored, read).RunLabel);
    }

    [Fact]
    public void WithoutTextTheLongerPromptLengthIsKept()
    {
        var stored = Traced(Call(0, "m-a", 1, 1));
        var read = new AssistantTurn
        {
            TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "user-1", PromptCharCount = 5,
        };

        Assert.Equal(22, TurnMerger.Merge(stored, read).PromptCharCount);
    }

    [Fact]
    public void TwoDifferentTurnsCannotBeMerged()
    {
        var a = Traced(Call(0, "m-a", 1, 1));
        var b = new AssistantTurn { TenantId = "t1", VendorId = Vendor, TraceId = "trace-2", AppId = "app-1", OccurredAt = T0, UserId = "user-1" };

        Assert.Throws<ArgumentException>(() => TurnMerger.Merge(a, b));
    }

    [Fact]
    public void AreSame_ComparesEveryFieldAndTheStepsInOrder()
    {
        var a = Traced(Call(0, "m-a", 100, 10), Call(1, "m-b", 200, 20));
        var same = Traced(Call(0, "m-a", 100, 10), Call(1, "m-b", 200, 20));
        var differentStep = Traced(Call(0, "m-a", 100, 10), Call(1, "m-b", 201, 20));
        var fewerSteps = Traced(Call(0, "m-a", 100, 10));

        Assert.True(TurnMerger.AreSame(a, same));
        Assert.False(TurnMerger.AreSame(a, differentStep));
        Assert.False(TurnMerger.AreSame(a, fewerSteps));
        Assert.False(TurnMerger.AreSame(a, Untraced()));
    }

    [Fact]
    public void TheTimeAndTheUserOfAStoredTurnAreNeverReplaced()
    {
        var stored = Traced(Call(0, "m-a", 1, 1));
        var later = new AssistantTurn
        {
            TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0.AddSeconds(3), UserId = "user-2",
        };

        var merged = TurnMerger.Merge(stored, later);

        Assert.Equal(T0, merged.OccurredAt);
        Assert.Equal("user-1", merged.UserId);
    }

    [Fact]
    public void AReadWithTheSameNumberOfStepsReplacesTheTrace_EvenWithLowerTokens()
    {
        // The rule is "at least as many steps": it is a statement about completeness, not about the figures, so a read
        // with as many steps wins even if its tokens differ.
        var stored = Traced(Call(0, "m-a", 100, 10));
        var read = Traced(Call(0, "m-a", 40, 4));

        Assert.Equal(40, TurnMerger.Merge(stored, read).InputTokens);
    }
}
