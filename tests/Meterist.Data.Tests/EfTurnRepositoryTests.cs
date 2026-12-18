using Meterist.Core.Models;
using Meterist.Core.Persistence;
using Meterist.Core.Vendors;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Meterist.Data.Tests;

public class EfTurnRepositoryTests : IDisposable
{
    private static readonly Guid Vendor = VendorCatalog.GeminiEnterprise.Id;
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection;
    private readonly MeteristDbContext _context;
    private readonly EfTurnRepository _repository;

    public EfTurnRepositoryTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _context = new MeteristDbContext(new DbContextOptionsBuilder<MeteristDbContext>().UseSqlite(_connection).Options);
        _context.Database.Migrate();
        _repository = new EfTurnRepository(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    private static AssistantTurnStep Call(int ordinal, string model, long input, long output) => new()
    {
        Ordinal = ordinal, Kind = TurnStepKind.GenerateContent, Name = model, StartedAt = T0.AddSeconds(ordinal),
        DurationMs = 100 + ordinal, InputTokens = input, OutputTokens = output,
    };

    private static AssistantTurn Turn(
        string trace = "trace-1",
        string tenant = "t1",
        string user = "user-1",
        DateTime? at = null,
        string? prompt = "synthetic prompt alpha",
        string? label = null,
        Guid? vendor = null,
        int? reply = null,
        params AssistantTurnStep[] steps) => new()
    {
        TenantId = tenant, VendorId = vendor ?? Vendor, TraceId = trace, AppId = "app-1", OccurredAt = at ?? T0, UserId = user,
        UserEmail = "a@example.test", SelectionMode = TurnSelectionMode.Auto, AuditModel = "model-audit", AnswerState = "SUCCEEDED",
        LogInsertId = "ins-" + trace, SessionId = "sess-1", PromptText = prompt, PromptCharCount = prompt?.Length ?? 0, ReplyCharCount = reply, RunLabel = label,
        Traced = steps.Length > 0, StartedAt = steps.Length > 0 ? T0 : null, DurationMs = steps.Length > 0 ? 900 : null,
        CallCount = steps.Count(s => s.Kind == TurnStepKind.GenerateContent),
        InputTokens = steps.Sum(s => s.InputTokens ?? 0), OutputTokens = steps.Sum(s => s.OutputTokens ?? 0), Steps = [.. steps],
    };

    [Fact]
    public async Task ReplyCharCount_RoundTrips_IsFilledInByALaterRead_AndNeverErasedByOneWithoutIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: [Call(0, "model-a", 100, 10)])], ct);
        Assert.Null(Assert.Single(await All()).ReplyCharCount);

        Assert.Equal(new TurnUpsertResult(0, 1, 0), await _repository.UpsertAsync("t1", Vendor, [Turn(reply: 6000, steps: [Call(0, "model-a", 100, 10)])], ct));
        Assert.Equal(6000, Assert.Single(await All()).ReplyCharCount);

        // A later read that lacks the length (for example the log entry has aged out) leaves the stored one alone.
        Assert.Equal(new TurnUpsertResult(0, 0, 1), await _repository.UpsertAsync("t1", Vendor, [Turn(steps: [Call(0, "model-a", 100, 10)])], ct));
        Assert.Equal(6000, Assert.Single(await All()).ReplyCharCount);
    }

    [Fact]
    public async Task ConversationIdAndFinishReason_RoundTrip_AndAReReadThatAddsThemUpdatesTheStoredTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: [Call(0, "model-a", 100, 10)])], ct);

        var richer = Turn(steps:
        [
            new AssistantTurnStep
            {
                Ordinal = 0, Kind = TurnStepKind.GenerateContent, Name = "model-a", StartedAt = T0, DurationMs = 100, InputTokens = 100, OutputTokens = 10,
                FinishReason = "stop",
            },
        ]);
        var withConversation = new AssistantTurn
        {
            TenantId = richer.TenantId, VendorId = richer.VendorId, TraceId = richer.TraceId, AppId = richer.AppId, OccurredAt = richer.OccurredAt, UserId = richer.UserId,
            UserEmail = richer.UserEmail, SelectionMode = richer.SelectionMode, AuditModel = richer.AuditModel, AnswerState = richer.AnswerState, LogInsertId = richer.LogInsertId,
            SessionId = richer.SessionId, PromptText = richer.PromptText, PromptCharCount = richer.PromptCharCount, Traced = true, StartedAt = richer.StartedAt,
            DurationMs = richer.DurationMs, CallCount = richer.CallCount, InputTokens = richer.InputTokens, OutputTokens = richer.OutputTokens, Steps = richer.Steps,
            ConversationId = "conv-1",
        };

        Assert.Equal(new TurnUpsertResult(0, 1, 0), await _repository.UpsertAsync("t1", Vendor, [withConversation], ct));

        var stored = Assert.Single(await All());
        Assert.Equal("conv-1", stored.ConversationId);
        Assert.Equal("stop", stored.Steps[0].FinishReason);
        Assert.Equal(new TurnUpsertResult(0, 0, 1), await _repository.UpsertAsync("t1", Vendor, [withConversation], ct));
    }

    private Task<IReadOnlyList<AssistantTurn>> All(string tenant = "t1") =>
        _repository.QueryAsync(new TurnQuery(tenant, Vendor), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Upsert_StoresEveryFieldAndTheOrderedSteps_AndReadsThemBackAsUtc()
    {
        var ct = TestContext.Current.CancellationToken;
        var tool = new AssistantTurnStep { Ordinal = 1, Kind = TurnStepKind.ExecuteTool, Name = "execute_tool lookup", DurationMs = 5 };
        var turn = Turn(steps: [Call(0, "model-a", 100, 10), tool, Call(2, "model-b", 200, 20)], label: "run-1");

        var result = await _repository.UpsertAsync("t1", Vendor, [turn], ct);

        Assert.Equal(new TurnUpsertResult(1, 0, 0), result);
        var stored = Assert.Single(await All());
        Assert.Equal("trace-1", stored.TraceId);
        Assert.Equal("ins-trace-1", stored.LogInsertId);
        Assert.Equal("sess-1", stored.SessionId);
        Assert.Equal("app-1", stored.AppId);
        Assert.Equal(T0, stored.OccurredAt);
        Assert.Equal(DateTimeKind.Utc, stored.OccurredAt.Kind);
        Assert.Equal(T0, stored.StartedAt);
        Assert.Equal(DateTimeKind.Utc, stored.StartedAt!.Value.Kind);
        Assert.Equal(900, stored.DurationMs);
        Assert.Equal("user-1", stored.UserId);
        Assert.Equal("a@example.test", stored.UserEmail);
        Assert.Equal(TurnSelectionMode.Auto, stored.SelectionMode);
        Assert.Equal("model-audit", stored.AuditModel);
        Assert.Equal("SUCCEEDED", stored.AnswerState);
        Assert.Equal("synthetic prompt alpha", stored.PromptText);
        Assert.Equal(22, stored.PromptCharCount);
        Assert.True(stored.Traced);
        Assert.Equal(2, stored.CallCount);
        Assert.Equal((300L, 30L), (stored.InputTokens, stored.OutputTokens));
        Assert.Equal("run-1", stored.RunLabel);
        Assert.Equal(["model-a", "execute_tool lookup", "model-b"], stored.Steps.Select(s => s.Name));
        Assert.Equal([TurnStepKind.GenerateContent, TurnStepKind.ExecuteTool, TurnStepKind.GenerateContent], stored.Steps.Select(s => s.Kind));
        Assert.Equal(DateTimeKind.Utc, stored.Steps[0].StartedAt!.Value.Kind);
        Assert.Null(stored.Steps[1].InputTokens);
    }

    [Fact]
    public async Task Upsert_StoresTheModeAndStepKindAsReadableText()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 1, 1))], ct);

        await using var command = _connection.CreateCommand();
        command.CommandText = "SELECT (SELECT SelectionMode FROM AssistantTurns), (SELECT Kind FROM AssistantTurnSteps)";
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal("Auto", reader.GetString(0));
        Assert.Equal("GenerateContent", reader.GetString(1));
    }

    [Fact]
    public async Task Upsert_TheSameTurnAgain_IsUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 100, 10))], ct);

        var again = await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 100, 10))], ct);

        Assert.Equal(new TurnUpsertResult(0, 0, 1), again);
        Assert.Single(await All());
        Assert.Equal(1, await _context.AssistantTurnSteps.CountAsync(ct));
    }

    [Fact]
    public async Task Upsert_ARevisedCount_UpdatesTheTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 100, 10))], ct);

        var result = await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 150, 15))], ct);

        Assert.Equal(new TurnUpsertResult(0, 1, 0), result);
        var stored = Assert.Single(await All());
        Assert.Equal(150, stored.InputTokens);
        Assert.Equal(150, Assert.Single(stored.Steps).InputTokens);
    }

    [Fact]
    public async Task Upsert_AThinnerLaterRead_NeverMakesAStoredTurnWorse()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: [Call(0, "model-a", 100, 10), Call(1, "model-b", 200, 20)])], ct);

        // No trace, no prompt: what a read after the trace and the prompt have aged out or been sanitised looks like.
        var thin = Turn(prompt: null);
        var result = await _repository.UpsertAsync("t1", Vendor, [thin], ct);

        Assert.Equal(new TurnUpsertResult(0, 0, 1), result);
        var stored = Assert.Single(await All());
        Assert.True(stored.Traced);
        Assert.Equal(2, stored.Steps.Count);
        Assert.Equal(300, stored.InputTokens);
        Assert.Equal("synthetic prompt alpha", stored.PromptText);
    }

    [Fact]
    public async Task Upsert_ALateTrace_FillsInAnEarlierUntracedTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn()], ct);
        Assert.False(Assert.Single(await All()).Traced);

        var result = await _repository.UpsertAsync("t1", Vendor, [Turn(steps: [Call(0, "model-a", 100, 10), Call(1, "model-b", 200, 20)])], ct);

        Assert.Equal(new TurnUpsertResult(0, 1, 0), result);
        var stored = Assert.Single(await All());
        Assert.True(stored.Traced);
        Assert.Equal(2, stored.Steps.Count);
    }

    [Fact]
    public async Task Upsert_MoreSteps_ReplaceTheOldStepRows()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 100, 10))], ct);

        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: [Call(0, "model-a", 100, 10), Call(1, "model-b", 200, 20)])], ct);

        Assert.Equal(2, await _context.AssistantTurnSteps.CountAsync(ct));
        Assert.Equal(["model-a", "model-b"], Assert.Single(await All()).Steps.Select(s => s.Name));
    }

    [Fact]
    public async Task Plan_DecidesTheSameAsUpsert_AndWritesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(trace: "trace-1", steps: Call(0, "model-a", 100, 10))], ct);

        var plan = await _repository.PlanUpsertAsync(
            "t1", Vendor, [Turn(trace: "trace-1", steps: Call(0, "model-a", 150, 15)), Turn(trace: "trace-2")], ct);

        Assert.Equal(new TurnUpsertResult(1, 1, 0), plan);
        var stored = Assert.Single(await All());
        Assert.Equal(100, stored.InputTokens);
    }

    [Fact]
    public async Task Upsert_RejectsABadBatchBeforeStoringAnything()
    {
        var ct = TestContext.Current.CancellationToken;
        var good = Turn(trace: "trace-good");
        var otherTenant = Turn(trace: "trace-x", tenant: "t2");
        var noUser = Turn(trace: "trace-y", user: " ");
        var repeatedSteps = Turn(trace: "trace-z", steps: [Call(0, "model-a", 1, 1), Call(0, "model-b", 1, 1)]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpsertAsync("t1", Vendor, [good, otherTenant], ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpsertAsync("t1", Vendor, [good, noUser], ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpsertAsync("t1", Vendor, [good, repeatedSteps], ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpsertAsync("t1", Vendor, [good, good], ct));

        Assert.Empty(await All());
    }

    [Fact]
    public async Task Upsert_RejectionMessagesNameNeitherThePromptNorTheUser()
    {
        var ct = TestContext.Current.CancellationToken;
        var bad = Turn(trace: " ", prompt: "SENTINEL-PROMPT-DO-NOT-LEAK", user: "sentinel-user@example.test");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpsertAsync("t1", Vendor, [bad], ct));

        Assert.DoesNotContain("SENTINEL-PROMPT-DO-NOT-LEAK", error.Message);
        Assert.DoesNotContain("sentinel-user", error.Message);
    }

    [Fact]
    public async Task TheSameTraceIdInTwoTenants_IsTwoTurns()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(trace: "trace-1")], ct);
        await _repository.UpsertAsync("t2", Vendor, [Turn(trace: "trace-1", tenant: "t2")], ct);

        Assert.Single(await All("t1"));
        Assert.Single(await All("t2"));
    }

    [Fact]
    public async Task Query_FiltersByTimeUserAndLabel_InTimeOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor,
        [
            Turn(trace: "c", at: T0.AddMinutes(2), user: "user-2", label: "run-1"),
            Turn(trace: "a", at: T0, user: "user-1", label: "run-1"),
            Turn(trace: "b", at: T0.AddMinutes(1), user: "user-1"),
        ], ct);

        Assert.Equal(["a", "b", "c"], (await All()).Select(t => t.TraceId));
        Assert.Equal(["b", "c"], (await _repository.QueryAsync(new TurnQuery("t1", Vendor, Since: T0.AddMinutes(1)), ct)).Select(t => t.TraceId));
        Assert.Equal(["a"], (await _repository.QueryAsync(new TurnQuery("t1", Vendor, Until: T0.AddMinutes(1)), ct)).Select(t => t.TraceId));
        Assert.Equal(["a", "b"], (await _repository.QueryAsync(new TurnQuery("t1", Vendor, UserId: "user-1"), ct)).Select(t => t.TraceId));
        Assert.Equal(["a", "c"], (await _repository.QueryAsync(new TurnQuery("t1", Vendor, RunLabel: "run-1"), ct)).Select(t => t.TraceId));
    }

    [Fact]
    public async Task SetRunLabel_LabelsOnlyTheRangeAndUserGiven()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor,
        [
            Turn(trace: "a", at: T0, user: "user-1"),
            Turn(trace: "b", at: T0.AddMinutes(1), user: "user-2"),
            Turn(trace: "c", at: T0.AddMinutes(5), user: "user-1"),
        ], ct);

        var labelled = await _repository.SetRunLabelAsync("t1", Vendor, T0, T0.AddMinutes(2), "user-1", "run-9", ct);

        Assert.Equal(1, labelled);
        var turns = await All();
        Assert.Equal("run-9", turns.Single(t => t.TraceId == "a").RunLabel);
        Assert.Null(turns.Single(t => t.TraceId == "b").RunLabel);
        Assert.Null(turns.Single(t => t.TraceId == "c").RunLabel);
    }

    [Fact]
    public async Task Purge_TextOnly_ClearsThePromptAndKeepsTheRowAndItsLength()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 1, 1))], ct);

        var cleared = await _repository.PurgeAsync("t1", Vendor, null, textOnly: true, ct);

        Assert.Equal(1, cleared);
        var stored = Assert.Single(await All());
        Assert.Null(stored.PromptText);
        Assert.Equal(22, stored.PromptCharCount);
        Assert.Single(stored.Steps);
    }

    [Fact]
    public async Task Purge_DeletesTurnsAndTheirSteps_OnlyBeforeTheCutoff_AndOnlyForTheTenant()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor,
            [Turn(trace: "old", at: T0, steps: Call(0, "model-a", 1, 1)), Turn(trace: "new", at: T0.AddDays(1), steps: Call(0, "model-a", 1, 1))], ct);
        await _repository.UpsertAsync("t2", Vendor, [Turn(trace: "other", tenant: "t2", steps: Call(0, "model-a", 1, 1))], ct);

        var deleted = await _repository.PurgeAsync("t1", Vendor, T0.AddHours(1), textOnly: false, ct);

        Assert.Equal(1, deleted);
        Assert.Equal(["new"], (await All()).Select(t => t.TraceId));
        Assert.Single(await All("t2"));
        Assert.Equal(2, await _context.AssistantTurnSteps.CountAsync(ct));

        var rest = await _repository.PurgeAsync("t1", Vendor, null, textOnly: false, ct);
        Assert.Equal(1, rest);
        Assert.Equal(1, await _context.AssistantTurnSteps.CountAsync(ct));
    }

    [Fact]
    public async Task Upsert_AFailedSaveOfAStepsOnlyChange_LeavesNothingTrackedToRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 100, 10))], ct);
        _context.ChangeTracker.Clear();

        // A step insert that fails, so the save throws after the turn's step list has been rewritten.
        await _context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_step_insert BEFORE INSERT ON AssistantTurnSteps BEGIN SELECT RAISE(ABORT, 'forced'); END;", ct);

        await Assert.ThrowsAnyAsync<Exception>(() => _repository.UpsertAsync(
            "t1", Vendor, [Turn(steps: [Call(0, "model-a", 100, 10), Call(1, "model-b", 200, 20)])], ct));

        Assert.DoesNotContain(_context.ChangeTracker.Entries(), e => e.Entity is AssistantTurn or AssistantTurnStep);

        // With the cause gone, the next save on the same context must not retry the failed steps.
        await _context.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_step_insert", ct);
        await _context.SaveChangesAsync(ct);
        _context.ChangeTracker.Clear();
        var stored = Assert.Single(await All());
        Assert.Single(stored.Steps);
        Assert.Equal(1, await _context.AssistantTurnSteps.CountAsync(ct));
    }

    [Fact]
    public async Task Upsert_AReadWithFewerTracedSteps_KeepsTheMoreCompleteStoredTrace()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: [Call(0, "model-a", 100, 10), Call(1, "model-b", 200, 20)])], ct);
        _context.ChangeTracker.Clear();

        var result = await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 100, 10))], ct);

        Assert.Equal(new TurnUpsertResult(0, 0, 1), result);
        var stored = Assert.Single(await All());
        Assert.Equal(2, stored.Steps.Count);
        Assert.Equal(300, stored.InputTokens);
    }

    [Fact]
    public async Task Upsert_AKnownModeModelAndEmail_AreNotReplacedByUnknownOnes()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 1, 1))], ct);
        _context.ChangeTracker.Clear();
        var blank = new AssistantTurn
        {
            TenantId = "t1", VendorId = Vendor, TraceId = "trace-1", AppId = "app-1", OccurredAt = T0, UserId = "user-1",
        };

        await _repository.UpsertAsync("t1", Vendor, [blank], ct);

        _context.ChangeTracker.Clear();
        var stored = Assert.Single(await All());
        Assert.Equal(TurnSelectionMode.Auto, stored.SelectionMode);
        Assert.Equal("model-audit", stored.AuditModel);
        Assert.Equal("a@example.test", stored.UserEmail);
        Assert.Equal("SUCCEEDED", stored.AnswerState);
        Assert.True(stored.Traced);
    }

    [Fact]
    public async Task Upsert_APromptClearedByPurge_ComesBackWhenTheVendorStillReturnsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn()], ct);
        await _repository.PurgeAsync("t1", Vendor, null, textOnly: true, ct);
        _context.ChangeTracker.Clear();
        Assert.Null(Assert.Single(await All()).PromptText);

        await _repository.UpsertAsync("t1", Vendor, [Turn()], ct);

        _context.ChangeTracker.Clear();
        Assert.Equal("synthetic prompt alpha", Assert.Single(await All()).PromptText);
    }

    [Fact]
    public async Task TheSameTraceIdUnderTwoVendors_IsTwoTurns()
    {
        var ct = TestContext.Current.CancellationToken;
        var other = VendorCatalog.ClaudeEnterprise.Id;
        await _repository.UpsertAsync("t1", Vendor, [Turn(trace: "trace-1")], ct);
        await _repository.UpsertAsync("t1", other, [Turn(trace: "trace-1", vendor: other)], ct);

        Assert.Single(await _repository.QueryAsync(new TurnQuery("t1", Vendor), ct));
        Assert.Single(await _repository.QueryAsync(new TurnQuery("t1", other), ct));
    }

    [Fact]
    public async Task Upsert_ReadsTheStoredTurnFromTheDatabase_NotJustTheTracker()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 100, 10))], ct);

        // A new context over the same database, as a later run would have.
        await using var fresh = new MeteristDbContext(new DbContextOptionsBuilder<MeteristDbContext>().UseSqlite(_connection).Options);
        var repository = new EfTurnRepository(fresh);

        var again = await repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 100, 10))], ct);
        var revised = await repository.UpsertAsync("t1", Vendor, [Turn(steps: Call(0, "model-a", 120, 12))], ct);

        Assert.Equal(new TurnUpsertResult(0, 0, 1), again);
        Assert.Equal(new TurnUpsertResult(0, 1, 0), revised);
        fresh.ChangeTracker.Clear();
        Assert.Equal(120, Assert.Single(await repository.QueryAsync(new TurnQuery("t1", Vendor), ct)).InputTokens);
    }

    [Fact]
    public async Task Upsert_RefusesAUserIdThatIsNotLowercase_AnUntracedTurnWithSteps_AndAValueTooLong_WithoutEchoingIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var upper = Turn(user: "User-1");
        var tracedFalseWithSteps = new AssistantTurn
        {
            TenantId = "t1", VendorId = Vendor, TraceId = "trace-s", AppId = "app-1", OccurredAt = T0, UserId = "user-1",
            Traced = false, Steps = [Call(0, "model-a", 1, 1)],
        };
        var tooLong = Turn(label: new string('x', 129));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpsertAsync("t1", Vendor, [upper], ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpsertAsync("t1", Vendor, [tracedFalseWithSteps], ct));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.UpsertAsync("t1", Vendor, [tooLong], ct));

        Assert.DoesNotContain("xxxx", error.Message);
        Assert.Empty(await All());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SetRunLabel_RefusesABlankLabel(string label) =>
        await Assert.ThrowsAsync<ArgumentException>(
            () => _repository.SetRunLabelAsync("t1", Vendor, T0, T0.AddDays(1), null, label, TestContext.Current.CancellationToken));

    [Fact]
    public async Task CountForPurge_CountsExactlyWhatPurgeWouldAffect_ForEveryCombination()
    {
        var ct = TestContext.Current.CancellationToken;
        await _repository.UpsertAsync("t1", Vendor,
        [
            Turn(trace: "old-text", at: T0, prompt: "synthetic prompt"),
            Turn(trace: "old-notext", at: T0.AddMinutes(1), prompt: null),
            Turn(trace: "new-text", at: T0.AddDays(2), prompt: "synthetic prompt"),
        ], ct);
        await _repository.UpsertAsync("t2", Vendor, [Turn(trace: "other", tenant: "t2")], ct);
        await _repository.UpsertAsync("t1", VendorCatalog.ClaudeEnterprise.Id, [Turn(trace: "other-vendor", vendor: VendorCatalog.ClaudeEnterprise.Id)], ct);
        var cutoff = T0.AddDays(1);

        Assert.Equal(3, await _repository.CountForPurgeAsync("t1", Vendor, null, textOnly: false, ct));
        Assert.Equal(2, await _repository.CountForPurgeAsync("t1", Vendor, null, textOnly: true, ct));
        Assert.Equal(2, await _repository.CountForPurgeAsync("t1", Vendor, cutoff, textOnly: false, ct));
        Assert.Equal(1, await _repository.CountForPurgeAsync("t1", Vendor, cutoff, textOnly: true, ct));
        Assert.Equal(0, await _repository.CountForPurgeAsync("t3", Vendor, null, textOnly: false, ct));

        // The count and the purge agree, and a text-only purge touches only the turns that had text.
        Assert.Equal(1, await _repository.PurgeAsync("t1", Vendor, cutoff, textOnly: true, ct));
        Assert.Equal(0, await _repository.CountForPurgeAsync("t1", Vendor, cutoff, textOnly: true, ct));
        Assert.Equal(1, await _repository.CountForPurgeAsync("t1", Vendor, null, textOnly: true, ct));
        Assert.Equal(3, await _repository.CountForPurgeAsync("t1", Vendor, null, textOnly: false, ct));
        Assert.Equal(3, await _repository.PurgeAsync("t1", Vendor, null, textOnly: false, ct));
        Assert.Single(await _repository.QueryAsync(new TurnQuery("t2", Vendor), ct));   // another tenant is untouched
        Assert.Single(await _repository.QueryAsync(new TurnQuery("t1", VendorCatalog.ClaudeEnterprise.Id), ct));   // and so is another vendor
    }

    [Fact]
    public async Task CountForPurge_ATurnExactlyAtTheCutoffIsNotIncluded_AndAnEmptyPromptCountsAsText()
    {
        var ct = TestContext.Current.CancellationToken;
        var cutoff = T0.AddHours(1);
        await _repository.UpsertAsync("t1", Vendor,
        [
            Turn(trace: "before", at: cutoff.AddTicks(-1), prompt: "synthetic prompt", steps: Call(0, "model-a", 1, 1)),
            Turn(trace: "at", at: cutoff, prompt: "synthetic prompt"),
            Turn(trace: "empty-text", at: T0, prompt: ""),
        ], ct);

        Assert.Equal(2, await _repository.CountForPurgeAsync("t1", Vendor, cutoff, textOnly: false, ct));   // "at" is not before itself
        Assert.Equal(2, await _repository.CountForPurgeAsync("t1", Vendor, cutoff, textOnly: true, ct));    // the empty string is stored text, counted and cleared alike
        Assert.Equal(2, await _repository.PurgeAsync("t1", Vendor, cutoff, textOnly: true, ct));

        Assert.Equal(2, await _repository.PurgeAsync("t1", Vendor, cutoff, textOnly: false, ct));
        Assert.Equal(0, await _context.AssistantTurnSteps.CountAsync(ct));   // the cascade removed every step: this was the only tenant
        Assert.Equal(["at"], (await All()).Select(t => t.TraceId));
    }
}
