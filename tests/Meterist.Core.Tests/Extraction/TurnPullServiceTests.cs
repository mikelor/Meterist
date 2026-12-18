using Meterist.Core.Extraction;
using Meterist.Core.Models;
using Meterist.Core.Persistence;
using Meterist.Core.Vendors;
using Microsoft.Extensions.Logging;

namespace Meterist.Core.Tests.Extraction;

public class TurnPullServiceTests
{
    private const string PromptSentinel = "SENTINEL-PROMPT-DO-NOT-LEAK";
    private static readonly Guid Vendor = VendorCatalog.GeminiEnterprise.Id;
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static AssistantTurn Turn(string trace, int minute = 0, string? prompt = null, bool traced = true) => new()
    {
        TenantId = "t1", VendorId = Vendor, TraceId = trace, AppId = "app-1", OccurredAt = T0.AddMinutes(minute), UserId = "ann@example.test",
        UserEmail = "ann@example.test", PromptText = prompt, Traced = traced, CallCount = traced ? 1 : 0,
        Steps = traced ? [new AssistantTurnStep { Ordinal = 0, Kind = TurnStepKind.GenerateContent, Name = "model-a", InputTokens = 1, OutputTokens = 1 }] : [],
    };

    private static (TurnPullService Service, FakeSource Source, FakeRepository Repository, ListLogger Logger) Build(
        IReadOnlyList<AssistantTurn>? turns = null, Exception? sourceThrows = null, FakeRepository? repository = null)
    {
        var source = new FakeSource { Turns = turns ?? [], Throws = sourceThrows };
        repository ??= new FakeRepository();
        var logger = new ListLogger();
        return (new TurnPullService([source], repository, logger, new FixedClock(T0.AddDays(1))), source, repository, logger);
    }

    [Fact]
    public async Task Pull_StoresTheTurns_AndReportsCountsOnly()
    {
        var (service, source, repository, _) = Build([Turn("a"), Turn("b", 1, traced: false)]);

        var outcome = await service.PullAsync("t1", Vendor, T0, T0.AddHours(1), "run-1", dryRun: false, TestContext.Current.CancellationToken);

        Assert.Equal(new TurnUpsertResult(2, 0, 0), outcome.Stored);
        Assert.Equal(2, outcome.TurnCount);
        Assert.Equal(["a", "b"], repository.Stored.Select(t => t.TraceId));
        Assert.Equal(("t1", T0, T0.AddHours(1), "run-1"), (source.TenantId, source.Since, source.Until, source.RunLabel));
        Assert.False(outcome.DryRun);
    }

    [Fact]
    public async Task Pull_ADryRun_WritesNothing_AndSkipsTheReadBack()
    {
        var (service, _, repository, _) = Build([Turn("a")]);

        var outcome = await service.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, dryRun: true, TestContext.Current.CancellationToken);

        Assert.Equal(new TurnUpsertResult(1, 0, 0), outcome.Stored);
        Assert.Empty(repository.Stored);
        Assert.Equal(0, repository.Queries);
    }

    [Fact]
    public async Task Pull_ReadsBackWhatItWrote_AndFailsNamingHowManyWhenSomeAreMissing()
    {
        var repository = new FakeRepository { DropOnWrite = ["b"] };
        var (service, _, _, _) = Build([Turn("a"), Turn("b", 1), Turn("c", 2)], repository: repository);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, dryRun: false, TestContext.Current.CancellationToken));

        Assert.Contains("could not read back 1 of 3 turn(s)", error.Message);
        Assert.DoesNotContain("\"b\"", error.Message);
    }

    [Fact]
    public async Task Pull_ARePullOfAStoredTurnWithALaterTime_IsNotAFalseReadBackFailure()
    {
        var repository = new FakeRepository();
        var first = new TurnPullService([new FakeSource { Turns = [Turn("a", minute: 0)] }], repository, new ListLogger(), new FixedClock(T0.AddDays(1)));
        var again = new TurnPullService([new FakeSource { Turns = [Turn("a", minute: 90)] }], repository, new ListLogger(), new FixedClock(T0.AddDays(1)));

        await first.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, false, TestContext.Current.CancellationToken);
        var outcome = await again.PullAsync("t1", Vendor, T0.AddHours(1), T0.AddHours(3), null, false, TestContext.Current.CancellationToken);

        Assert.Equal(1, outcome.TurnCount);   // the stored row keeps its earlier time, outside the second window's turns, and is still found
    }

    [Fact]
    public async Task Pull_AWindowTheVendorCouldNotServe_IsRefusedForAnyCaller()
    {
        var (service, source, _, _) = Build();   // the clock is T0 + 1 day

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PullAsync("t1", Vendor, T0, T0.AddDays(31), null, false, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PullAsync("t1", Vendor, T0.AddDays(-60), T0.AddDays(-50), null, false, TestContext.Current.CancellationToken));

        Assert.Equal(0, source.Calls);
    }

    [Fact]
    public async Task Pull_NothingToStore_IsSuccessWithAnEmptyOutcome()
    {
        var (service, _, repository, _) = Build([]);

        var outcome = await service.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, dryRun: false, TestContext.Current.CancellationToken);

        Assert.Equal(0, outcome.TurnCount);
        Assert.Equal(new TurnUpsertResult(0, 0, 0), outcome.Stored);
        Assert.Equal(0, repository.Queries);
    }

    [Fact]
    public async Task Pull_WhenNoTurnHasATrace_AddsAWarning_AndKeepsTheSourcesWarnings()
    {
        var source = new FakeSource { Turns = [Turn("a", traced: false), Turn("b", 1, traced: false)], UntracedTurns = 2, Warnings = ["from the source"] };
        var service = new TurnPullService([source], new FakeRepository(), new ListLogger(), new FixedClock(T0.AddDays(1)));

        var outcome = await service.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, false, TestContext.Current.CancellationToken);

        Assert.Equal("from the source", outcome.Warnings[0]);
        Assert.Contains("None of the turns had model-call data", outcome.Warnings[1]);
    }

    [Fact]
    public async Task Pull_AVendorWithNoSource_SaysSo()
    {
        var (service, _, _, _) = Build();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PullAsync("t1", VendorCatalog.ClaudeEnterprise.Id, T0, T0.AddHours(1), null, false, TestContext.Current.CancellationToken));

        Assert.Contains("no assistant-turn source", error.Message);
    }

    [Fact]
    public async Task Pull_ABackwardsWindowOrALongLabel_IsRefusedBeforeAnyRead()
    {
        var (service, source, _, _) = Build();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PullAsync("t1", Vendor, T0, T0, null, false, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PullAsync("t1", Vendor, T0, T0.AddHours(1), new string('x', 129), false, TestContext.Current.CancellationToken));

        Assert.Equal(0, source.Calls);
    }

    [Fact]
    public async Task Pull_ASourceFailure_StoresNothing_AndReportsOnlyTheTypeOfAnUnexpectedOne()
    {
        var (service, _, repository, _) = Build(sourceThrows: new HttpRequestException(PromptSentinel + " must not be echoed"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, false, TestContext.Current.CancellationToken));

        Assert.Contains("HttpRequestException", error.Message);
        Assert.DoesNotContain(PromptSentinel, error.Message);
        Assert.Empty(repository.Stored);
    }

    [Fact]
    public async Task Pull_AnInvalidOperationFromTheSource_PassesThroughUnchanged()
    {
        var (service, _, _, _) = Build(sourceThrows: new InvalidOperationException("The credential has no AppId."));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, false, TestContext.Current.CancellationToken));

        Assert.Equal("The credential has no AppId.", error.Message);
    }

    [Fact]
    public async Task Pull_ACancellation_IsNotWrapped()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var (service, _, _, _) = Build(sourceThrows: new OperationCanceledException(cts.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, false, cts.Token));
    }

    [Fact]
    public async Task Pull_NeverLogsATurnAPromptOrAUser()
    {
        var (service, _, _, logger) = Build([Turn("a", prompt: PromptSentinel)]);

        await service.PullAsync("t1", Vendor, T0, T0.AddHours(1), "run-1", false, TestContext.Current.CancellationToken);
        var failing = new TurnPullService([new FakeSource { Turns = [Turn("a", prompt: PromptSentinel)] }], new FakeRepository { DropOnWrite = ["a"] }, logger, new FixedClock(T0.AddDays(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => failing.PullAsync("t1", Vendor, T0, T0.AddHours(1), null, false, TestContext.Current.CancellationToken));

        Assert.NotEmpty(logger.Lines);
        foreach (var line in logger.Lines)
        {
            Assert.DoesNotContain(PromptSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain("ann@example.test", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Pull_ARelativeStartOf30d_ResolvedBeforeThePull_IsNotRefusedBecauseTheClockMovedOn()
    {
        var clock = new SteppingClock(T0.AddDays(1), TimeSpan.FromMilliseconds(3));
        var source = new FakeSource { Turns = [Turn("a")] };
        var service = new TurnPullService([source], new FakeRepository(), new ListLogger(), clock);

        var (since, until) = service.ResolveWindow("30d", null);
        var outcome = await service.PullAsync("t1", Vendor, since, until, null, dryRun: true, TestContext.Current.CancellationToken);

        Assert.Equal(1, outcome.TurnCount);
    }

    [Fact]
    public void ResolveWindow_UsesTheServicesClock()
    {
        var (service, _, _, _) = Build();

        var (since, until) = service.ResolveWindow(null, null);

        Assert.Equal((T0.AddDays(1).AddHours(-24), T0.AddDays(1)), (since, until));
        Assert.Equal(T0.AddDays(1), service.UtcNow);
    }

    // ---- doubles ----

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    /// <summary>A clock that moves on each time it is read, as the real one does between resolving a window and pulling it.</summary>
    private sealed class SteppingClock(DateTime start, TimeSpan step) : TimeProvider
    {
        private DateTime _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            var value = _now;
            _now += step;
            return new DateTimeOffset(value, TimeSpan.Zero);
        }
    }

    private sealed class FakeSource : IVendorTurnSource
    {
        public Guid VendorId => Vendor;

        public IReadOnlyList<AssistantTurn> Turns { get; init; } = [];

        public Exception? Throws { get; init; }

        public int UntracedTurns { get; init; }

        public IReadOnlyList<string> Warnings { get; init; } = [];

        public int Calls { get; private set; }

        public string? TenantId { get; private set; }

        public DateTime Since { get; private set; }

        public DateTime Until { get; private set; }

        public string? RunLabel { get; private set; }

        public Task<TurnFetch> FetchTurnsAsync(string tenantId, DateTime since, DateTime until, string? runLabel, CancellationToken cancellationToken = default)
        {
            Calls++;
            (TenantId, Since, Until, RunLabel) = (tenantId, since, until, runLabel);
            return Throws is not null
                ? throw Throws
                : Task.FromResult(new TurnFetch { Turns = Turns, UntracedTurns = UntracedTurns, Warnings = Warnings });
        }
    }

    private sealed class FakeRepository : ITurnRepository
    {
        public List<AssistantTurn> Stored { get; } = [];

        public IReadOnlyCollection<string> DropOnWrite { get; init; } = [];

        public int Queries { get; private set; }

        public Task<TurnUpsertResult> UpsertAsync(string tenantId, Guid vendorId, IEnumerable<AssistantTurn> turns, CancellationToken cancellationToken = default)
        {
            var list = turns.ToList();
            // A turn already stored keeps its stored time, as the real repository does.
            Stored.AddRange(list.Where(t => !DropOnWrite.Contains(t.TraceId) && Stored.All(s => s.TraceId != t.TraceId)));
            return Task.FromResult(new TurnUpsertResult(list.Count, 0, 0));
        }

        public Task<TurnUpsertResult> PlanUpsertAsync(string tenantId, Guid vendorId, IEnumerable<AssistantTurn> turns, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TurnUpsertResult(turns.Count(), 0, 0));

        public Task<IReadOnlyList<AssistantTurn>> QueryAsync(TurnQuery query, CancellationToken cancellationToken = default)
        {
            Queries++;
            return Task.FromResult<IReadOnlyList<AssistantTurn>>(Stored.Where(t => t.OccurredAt >= query.Since && t.OccurredAt < query.Until).ToList());
        }

        public Task<int> SetRunLabelAsync(string tenantId, Guid vendorId, DateTime since, DateTime until, string? userId, string label, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> PurgeAsync(string tenantId, Guid vendorId, DateTime? before, bool textOnly, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> CountForPurgeAsync(string tenantId, Guid vendorId, DateTime? before, bool textOnly, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private sealed class ListLogger : ILogger<TurnPullService>
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines => _lines;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Add(formatter(state, exception));
    }
}
