using System.Reflection;
using Meterist.Core.Models;
using Meterist.Core.Vendors;
using Meterist.Vendors.GeminiEnterprise;

namespace Meterist.Vendors.Tests.GeminiEnterprise;

/// <summary>The join of audit entries to trace steps. Pure, so there is no network and no database; every person, prompt and ID is invented.</summary>
public class GeminiTurnJoinerTests
{
    private const string PromptSentinel = "SENTINEL-PROMPT-DO-NOT-LEAK";

    private static readonly Guid Vendor = VendorCatalog.GeminiEnterprise.Id;
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AuditTurnEntry Entry(
        string trace = "trace-1",
        DateTime? at = null,
        string? user = "Ann@Example.test",
        TurnSelectionMode mode = TurnSelectionMode.Auto,
        string? model = "model-audit",
        string? requested = null,
        string? prompt = null,
        bool elided = false,
        string? state = "SUCCEEDED",
        int? reply = null) => new()
    {
        Timestamp = at ?? T0, InsertId = "ins-" + trace, TraceId = trace, AppId = "app-1", UserPrincipal = user, SelectionMode = mode,
        Model = model, RequestedModel = requested, AnswerState = state, SessionId = "sess-1", PromptText = prompt, ContentElided = elided, ReplyCharCount = reply,
    };

    private static TraceStep Call(string model, long? input, long? output, int second) => new()
    {
        Kind = TurnStepKind.GenerateContent, Name = model, StartedAt = T0.AddSeconds(second), DurationMs = 100, InputTokens = input, OutputTokens = output,
    };

    private static TraceStep Tool(string name, int second) => new() { Kind = TurnStepKind.ExecuteTool, Name = name, StartedAt = T0.AddSeconds(second), DurationMs = 5 };

    private static TurnTrace Trace(string id, params TraceStep[] steps) => new()
    {
        TraceId = id, StartedAt = T0.AddMilliseconds(-10), DurationMs = 9000, Steps = steps,
    };

    private static TurnJoinResult Join(IEnumerable<AuditTurnEntry> entries, IEnumerable<TurnTrace> traces, string? label = null) =>
        GeminiTurnJoiner.Join("t1", Vendor, entries, traces, label);

    [Fact]
    public void TheConversationIdAndFinishReasons_PassFromTheTraceToTheTurn_AndAnUnsafeOrOverlongOneIsDropped()
    {
        var call = new TraceStep { Kind = TurnStepKind.GenerateContent, Name = "model-a", StartedAt = T0, DurationMs = 100, InputTokens = 1, OutputTokens = 1, FinishReason = "stop" };

        var turn = Assert.Single(Join([Entry()], [new TurnTrace { TraceId = "trace-1", ConversationId = "conv-1", Steps = [call] }]).Turns);
        var unsafeId = Assert.Single(Join([Entry("trace-2")], [new TurnTrace { TraceId = "trace-2", ConversationId = "has space", Steps = [call] }]).Turns);
        var untraced = Assert.Single(Join([Entry("trace-3")], []).Turns);

        Assert.Equal("conv-1", turn.ConversationId);
        Assert.Equal("stop", turn.Steps[0].FinishReason);
        Assert.Null(unsafeId.ConversationId);
        Assert.Null(untraced.ConversationId);
    }

    [Fact]
    public void TheReplyLength_PassesToTheTurn_ANegativeOneIsDropped_AndRepeatedEntriesTakeTheLongest_InAnyOrder()
    {
        var turn = Assert.Single(Join([Entry("trace-1", reply: 6000)], [Trace("trace-1", Call("model-a", 1, 1, 0))]).Turns);
        var negative = Assert.Single(Join([Entry("trace-2", reply: -5)], []).Turns);
        var none = Assert.Single(Join([Entry("trace-3")], []).Turns);

        Assert.Equal(6000, turn.ReplyCharCount);
        Assert.Null(negative.ReplyCharCount);
        Assert.Null(none.ReplyCharCount);

        var one = Entry("trace-4", reply: 100);
        var other = Entry("trace-4", reply: 900);
        Assert.Equal(900, Assert.Single(Join([one, other], []).Turns).ReplyCharCount);
        Assert.Equal(900, Assert.Single(Join([other, one], []).Turns).ReplyCharCount);
        Assert.Equal(100, Assert.Single(Join([one, Entry("trace-4")], []).Turns).ReplyCharCount);   // an entry without a length does not lower it
    }

    [Fact]
    public void ATracedTurn_TakesItsFactsFromTheEntryAndItsStepsAndTotalsFromTheTrace()
    {
        var result = Join(
            [Entry(prompt: "synthetic prompt")],
            [Trace("trace-1", Call("model-a", 100, 10, 1), Tool("execute_tool lookup", 2), Call("model-b", 200, 20, 3))]);

        var turn = Assert.Single(result.Turns);
        Assert.Equal(("t1", Vendor, "trace-1", "app-1"), (turn.TenantId, turn.VendorId, turn.TraceId, turn.AppId));
        Assert.Equal(("ins-trace-1", "sess-1"), (turn.LogInsertId, turn.SessionId));
        Assert.Equal(T0, turn.OccurredAt);
        Assert.Equal(T0.AddMilliseconds(-10), turn.StartedAt);
        Assert.Equal(9000, turn.DurationMs);
        Assert.Equal(("ann@example.test", "ann@example.test"), (turn.UserId, turn.UserEmail));
        Assert.Equal(TurnSelectionMode.Auto, turn.SelectionMode);
        Assert.Equal("model-audit", turn.AuditModel);
        Assert.Equal("SUCCEEDED", turn.AnswerState);
        Assert.Equal("synthetic prompt", turn.PromptText);
        Assert.Equal(16, turn.PromptCharCount);
        Assert.True(turn.Traced);
        Assert.Equal(2, turn.CallCount);   // the tool step is a step, not a model call
        Assert.Equal((300L, 30L), (turn.InputTokens, turn.OutputTokens));
        Assert.Equal([0, 1, 2], turn.Steps.Select(s => s.Ordinal));
        Assert.Equal(["model-a", "execute_tool lookup", "model-b"], turn.Steps.Select(s => s.Name));
        Assert.Equal([TurnStepKind.GenerateContent, TurnStepKind.ExecuteTool, TurnStepKind.GenerateContent], turn.Steps.Select(s => s.Kind));
        Assert.Null(turn.Steps[1].InputTokens);
        Assert.Equal((0, 0, 0, 0, 0, 0), (result.UntracedTurns, result.UnmatchedTraces, result.DuplicateEntries, result.TurnsWithoutUser, result.ElidedPrompts, result.InvalidEntries));
    }

    [Fact]
    public void ATurnWithNoTrace_IsUntraced_WithUnknownNotZeroTotals()
    {
        var result = Join([Entry()], []);

        var turn = Assert.Single(result.Turns);
        Assert.False(turn.Traced);
        Assert.Null(turn.StartedAt);
        Assert.Null(turn.DurationMs);
        Assert.Empty(turn.Steps);
        Assert.Equal((0, 0L, 0L), (turn.CallCount, turn.InputTokens, turn.OutputTokens));
        Assert.Equal(1, result.UntracedTurns);
    }

    [Fact]
    public void ATraceWithNoEntry_IsCountedAndNotStored()
    {
        var result = Join([Entry("trace-1")], [Trace("trace-1", Call("m", 1, 1, 1)), Trace("trace-other", Call("m", 1, 1, 1))]);

        Assert.Equal(["trace-1"], result.Turns.Select(t => t.TraceId));
        Assert.Equal(1, result.UnmatchedTraces);
    }

    [Fact]
    public void TheAuditModelAndTheStepModelsBothSurvive_WhenTheyDisagree()
    {
        var result = Join([Entry(model: "model-3.6-flash")], [Trace("trace-1", Call("model-3.5-flash", 10, 1, 1))]);

        var turn = Assert.Single(result.Turns);
        Assert.Equal("model-3.6-flash", turn.AuditModel);
        Assert.Equal("model-3.5-flash", Assert.Single(turn.Steps).Name);
    }

    [Fact]
    public void AnExplicitTurn_KeepsTheRequestedModel()
    {
        var result = Join([Entry(mode: TurnSelectionMode.Explicit, model: "model-b", requested: "model-b")], []);

        var turn = Assert.Single(result.Turns);
        Assert.Equal(TurnSelectionMode.Explicit, turn.SelectionMode);
        Assert.Equal("model-b", turn.RequestedModel);
    }

    [Fact]
    public void ModelCallsWithMissingTokens_AreCounted_AndTheirTokensAreSummedAsZero()
    {
        var result = Join([Entry()], [Trace("trace-1", Call("m", null, null, 1), Call("m", 50, 5, 2))]);

        var turn = Assert.Single(result.Turns);
        Assert.Equal(2, turn.CallCount);
        Assert.Equal((50L, 5L), (turn.InputTokens, turn.OutputTokens));
        Assert.Null(turn.Steps[0].InputTokens);   // the step still says it was missing
    }

    [Fact]
    public void TurnsComeBackOldestFirst_ThenByTraceId()
    {
        var result = Join(
            [Entry("c", T0.AddMinutes(2)), Entry("a", T0), Entry("b", T0)],
            []);

        Assert.Equal(["a", "b", "c"], result.Turns.Select(t => t.TraceId));
    }

    [Fact]
    public void TraceIdsAreMatchedWithoutRegardToCase()
    {
        var result = Join([Entry("ABC123")], [Trace("abc123", Call("m", 5, 1, 1))]);

        var turn = Assert.Single(result.Turns);
        Assert.True(turn.Traced);
        Assert.Equal("abc123", turn.TraceId);   // the key is lowercased, so one turn is one key however a source cased it
        Assert.Equal(0, result.UnmatchedTraces);
    }

    [Fact]
    public void DuplicateEntries_AreCombinedFieldByField_WhateverTheirOrder()
    {
        var thin = Entry(model: null, user: null, state: null);
        var full = Entry(prompt: "synthetic prompt");

        var first = Join([thin, full], []);
        var second = Join([full, thin], []);

        Assert.Equal(1, first.DuplicateEntries);
        Assert.Equal("synthetic prompt", Assert.Single(first.Turns).PromptText);
        Assert.Equal("synthetic prompt", Assert.Single(second.Turns).PromptText);
        Assert.Equal("model-audit", Assert.Single(second.Turns).AuditModel);
    }

    [Fact]
    public void DuplicateEntriesThatTie_GiveTheSameTurnInEveryOrder_AndCombineWhatEachKnows()
    {
        // Equally complete, but each knows something the other does not, and they disagree on the time.
        var a = Entry(at: T0.AddSeconds(2), model: "model-1", state: null, prompt: null);
        var b = Entry(at: T0, model: "model-2", state: "SUCCEEDED", prompt: null);
        var withSession = new AuditTurnEntry
        {
            Timestamp = T0.AddSeconds(1), TraceId = "trace-1", AppId = "app-1", UserPrincipal = "ann@example.test", SelectionMode = TurnSelectionMode.Auto,
            Model = "model-3", SessionId = "sess-2", InsertId = "ins-z", RequestedModel = "req-1",
        };

        AssistantTurn[] orders =
        [
            Assert.Single(Join([a, b, withSession], []).Turns),
            Assert.Single(Join([withSession, b, a], []).Turns),
            Assert.Single(Join([b, a, withSession], []).Turns),
        ];

        Assert.All(orders, t => Assert.True(TurnMerger.AreSame(orders[0], t)));
        Assert.Equal(T0, orders[0].OccurredAt);   // dated by the earliest entry
        Assert.Equal("SUCCEEDED", orders[0].AnswerState);   // a field one entry lacked is filled from the other
        Assert.Equal("req-1", orders[0].RequestedModel);
        Assert.False(string.IsNullOrEmpty(orders[0].SessionId));
    }

    [Fact]
    public void EntriesWhoseTraceIdDiffersOnlyByCase_AreOneTurn_InEveryOrder()
    {
        var upper = Entry("ABC", model: "model-x");
        var lower = Entry("abc", model: "model-x");

        var first = Join([upper, lower], []);
        var second = Join([lower, upper], []);

        Assert.Equal(1, first.DuplicateEntries);
        Assert.Equal("abc", Assert.Single(first.Turns).TraceId);
        Assert.Equal("abc", Assert.Single(second.Turns).TraceId);
    }

    [Fact]
    public void DuplicateTraces_ThatTieOnStepCount_ChooseTheSameOneInEveryOrder()
    {
        var early = new TurnTrace { TraceId = "trace-1", StartedAt = T0, DurationMs = 100, Steps = [Call("m", 1, 1, 1)] };
        var late = new TurnTrace { TraceId = "TRACE-1", StartedAt = T0.AddSeconds(5), DurationMs = 900, Steps = [Call("m", 99, 9, 1)] };

        var first = Assert.Single(Join([Entry()], [early, late]).Turns);
        var second = Assert.Single(Join([Entry()], [late, early]).Turns);

        Assert.True(TurnMerger.AreSame(first, second));
        Assert.Equal(T0, first.StartedAt);   // the earlier start wins the tie
    }

    [Fact]
    public void TextFieldsAreCutToTheirColumns_AndBlankOnesAreLeftOut()
    {
        var entry = new AuditTurnEntry
        {
            Timestamp = T0, TraceId = "trace-1", AppId = "app-1", UserPrincipal = new string('u', 300) + "@example.test",
            InsertId = new string('i', 200), SessionId = new string('s', 300), Model = new string('m', 200), RequestedModel = "   ",
            AnswerState = new string('a', 100),
        };

        var turn = Assert.Single(Join([entry], [Trace("trace-1", Call(new string('n', 400), 1, 1, 1))], new string('r', 200)).Turns);

        Assert.Equal(256, turn.UserId.Length);
        Assert.Null(turn.UserEmail);   // cut mid-address, so it is no longer an email
        Assert.Equal(128, turn.LogInsertId!.Length);
        Assert.Equal(256, turn.SessionId!.Length);
        Assert.Equal(128, turn.AuditModel!.Length);
        Assert.Null(turn.RequestedModel);
        Assert.Equal(64, turn.AnswerState!.Length);
        Assert.Equal(128, turn.RunLabel!.Length);
        Assert.Equal(256, turn.Steps[0].Name.Length);
    }

    [Fact]
    public void AnEntryWithABlankOrTooLongTraceOrAppId_IsCountedAndLeftOut_NotFatal()
    {
        var good = Entry("trace-ok");
        var longApp = new AuditTurnEntry { Timestamp = T0, TraceId = "t2", AppId = new string('a', 257) };
        var blankApp = new AuditTurnEntry { Timestamp = T0, TraceId = "t3", AppId = "  " };
        var longTrace = new AuditTurnEntry { Timestamp = T0, TraceId = new string('t', 129), AppId = "app-1" };

        var result = Join([good, longApp, blankApp, longTrace], []);

        Assert.Equal(["trace-ok"], result.Turns.Select(t => t.TraceId));
        Assert.Equal(3, result.InvalidEntries);
    }

    [Fact]
    public void NegativeTokenCountsAreNoCount_AndSumsSaturateInsteadOfOverflowing()
    {
        var result = Join(
            [Entry()],
            [Trace("trace-1", Call("m", -5, -1, 1), Call("m", long.MaxValue, 5, 2), Call("m", 10, 5, 3))]);

        var turn = Assert.Single(result.Turns);
        Assert.Null(turn.Steps[0].InputTokens);
        Assert.Equal(long.MaxValue, turn.InputTokens);
        Assert.Equal(10L, turn.OutputTokens);
        Assert.Equal(3, turn.CallCount);
    }

    [Fact]
    public void ReJoiningTheSameInputs_GivesTurnsTheMergeRuleSeesAsUnchanged()
    {
        AuditTurnEntry[] entries = [Entry("a", prompt: "synthetic prompt"), Entry("b", user: "Bob@Example.test")];
        TurnTrace[] traces = [Trace("a", Call("m", 1, 1, 2), Tool("execute_tool x", 1)), Trace("b", Call("n", 2, 2, 1))];

        var first = Join(entries, traces, "run-1");
        var again = Join(entries.Reverse(), traces.Reverse(), "run-1");

        Assert.Equal(first.Turns.Count, again.Turns.Count);
        for (var i = 0; i < first.Turns.Count; i++)
        {
            Assert.True(TurnMerger.AreSame(first.Turns[i], again.Turns[i]));
            Assert.True(TurnMerger.AreSame(first.Turns[i], TurnMerger.Merge(first.Turns[i], again.Turns[i])));
        }
    }

    [Fact]
    public void ADuplicateTrace_KeepsTheOneWithMoreSteps()
    {
        var result = Join([Entry()], [Trace("trace-1", Call("m", 1, 1, 1)), Trace("trace-1", Call("m", 1, 1, 1), Call("n", 2, 2, 2))]);

        Assert.Equal(2, Assert.Single(result.Turns).Steps.Count);
    }

    [Fact]
    public void AnElidedPrompt_IsCounted_AndStoredAsNoPrompt()
    {
        var result = Join([Entry(elided: true), Entry("trace-2")], []);

        Assert.Equal(1, result.ElidedPrompts);
        Assert.All(result.Turns, t => Assert.Null(t.PromptText));
    }

    [Fact]
    public void TheRunLabel_IsAppliedToEveryTurn_AndABlankOneIsNone()
    {
        Assert.All(Join([Entry("a"), Entry("b")], [], "  run-7  ").Turns, t => Assert.Equal("run-7", t.RunLabel));
        Assert.All(Join([Entry("a")], [], "  ").Turns, t => Assert.Null(t.RunLabel));
        Assert.All(Join([Entry("a")], []).Turns, t => Assert.Null(t.RunLabel));
    }

    [Fact]
    public void ANoUserEntry_IsKeptUnderTheUnknownUser_AndCounted()
    {
        var result = Join([Entry(user: null), Entry("trace-2", user: "  ")], []);

        Assert.All(result.Turns, t =>
        {
            Assert.Equal("(unknown)", t.UserId);
            Assert.Null(t.UserEmail);
        });
        Assert.Equal(2, result.TurnsWithoutUser);
    }

    [Theory]
    [InlineData("Ann@Example.test", "ann@example.test", "ann@example.test")]
    [InlineData("  ann@example.test  ", "ann@example.test", "ann@example.test")]
    [InlineData("user:Ann@Example.test", "ann@example.test", "ann@example.test")]
    [InlineData("principal://iam.googleapis.com/locations/global/workforcePools/pool-1/subject/Ann@Example.test", "ann@example.test", "ann@example.test")]
    [InlineData("PRINCIPAL://iam.googleapis.com/locations/global/workforcePools/pool-1/subject/abc-123", "abc-123", null)]
    [InlineData("principal://iam.googleapis.com/locations/global/workforcePools/pool-1/subject/a/b", "a/b", null)]
    [InlineData("serviceAccount:svc@proj.iam.gserviceaccount.com", "serviceaccount:svc@proj.iam.gserviceaccount.com", null)]   // not an email: it has a prefix
    [InlineData("user:principal://iam.googleapis.com/locations/global/workforcePools/pool-1/subject/Ann@Example.test", "ann@example.test", "ann@example.test")]
    [InlineData("principalSet://iam.googleapis.com/locations/global/workforcePools/pool-1/group/g1", "principalset://iam.googleapis.com/locations/global/workforcepools/pool-1/group/g1", null)]
    [InlineData("ann+tag@example.test", "ann+tag@example.test", "ann+tag@example.test")]
    [InlineData("a@b@c", "a@b@c", null)]
    [InlineData("an n@example.test", "an n@example.test", null)]
    [InlineData("principal://iam.googleapis.com/locations/global/workforcePools/pool-1/subject/x/subject/y", "x/subject/y", null)]
    [InlineData("some-opaque-id", "some-opaque-id", null)]
    [InlineData("principal://iam.googleapis.com/locations/global/workforcePools/pool-1/subject/", "(unknown)", null)]
    [InlineData("", "(unknown)", null)]
    [InlineData("   ", "(unknown)", null)]
    [InlineData(null, "(unknown)", null)]
    public void ParseUser_GivesAStableLowercaseIdAndAnEmailOnlyWhenThereIsOne(string? principal, string id, string? email) =>
        Assert.Equal((id, email), GeminiTurnJoiner.ParseUser(principal));

    [Fact]
    public void EveryTurnPassesTheRepositoriesRules_LowercaseUser_NoStepsWithoutATrace_UniqueOrdinals()
    {
        var result = Join(
            [Entry("a"), Entry("b", user: null), Entry("c", user: "principal://x/subject/ABC")],
            [Trace("a", Call("m", 1, 1, 1), Call("n", 1, 1, 2)), Trace("c", Tool("execute_tool x", 1))]);

        foreach (var turn in result.Turns)
        {
            Assert.Equal(turn.UserId.ToLowerInvariant(), turn.UserId);
            Assert.True(turn.Traced || turn.Steps.Count == 0);
            Assert.Equal(turn.Steps.Count, turn.Steps.Select(s => s.Ordinal).Distinct().Count());
        }
    }

    // ---- the privacy canary ----

    [Fact]
    public void TheSentinelPrompt_IsInOnlyThePromptTextOfATurn_AndOnlyWhenCaptureProvidedIt()
    {
        var withPrompt = Join([Entry(prompt: PromptSentinel)], [Trace("trace-1", Call("m", 1, 1, 1))]);
        var withoutPrompt = Join([Entry(prompt: null)], [Trace("trace-1", Call("m", 1, 1, 1))]);

        // The join passes the prompt through as the audit client gave it (the client reads it only when capture is on)...
        var turn = Assert.Single(withPrompt.Turns);
        Assert.Equal(PromptSentinel, turn.PromptText);
        Assert.Null(Assert.Single(withoutPrompt.Turns).PromptText);

        // ...and nowhere else on the turn, its steps, the counts or any ToString.
        foreach (var property in typeof(AssistantTurn).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.Name == nameof(AssistantTurn.PromptText) || property.GetValue(turn) is not { } value)
            {
                continue;
            }

            Assert.DoesNotContain(PromptSentinel, value.ToString() ?? string.Empty, StringComparison.Ordinal);
        }

        Assert.All(turn.Steps, step => Assert.DoesNotContain(PromptSentinel, step.Name, StringComparison.Ordinal));
        Assert.DoesNotContain(PromptSentinel, turn.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(PromptSentinel, withPrompt.ToString()!, StringComparison.Ordinal);
        foreach (var property in typeof(TurnJoinResult).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.PropertyType == typeof(int))
            {
                Assert.DoesNotContain(PromptSentinel, property.GetValue(withPrompt)!.ToString()!, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void TheResult_ExposesOnlyTurnsAndCounts_NoPromptOrUserOnTheSummary()
    {
        var names = typeof(TurnJoinResult).GetProperties().Select(p => p.Name).ToList();

        Assert.Equal(
            ["DuplicateEntries", "ElidedPrompts", "InvalidEntries", "Turns", "TurnsWithoutUser", "UnmatchedTraces", "UntracedTurns"],
            names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnEmptyWindow_IsAnEmptyResult()
    {
        var result = Join([], []);

        Assert.Empty(result.Turns);
        Assert.Equal((0, 0, 0, 0, 0, 0), (result.UntracedTurns, result.UnmatchedTraces, result.DuplicateEntries, result.TurnsWithoutUser, result.ElidedPrompts, result.InvalidEntries));
    }
}
