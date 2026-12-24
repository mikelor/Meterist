using Meterist.Core.Vendors;
using Meterist.Vendors.ClaudeEnterprise;

namespace Meterist.Vendors.Tests.ClaudeEnterprise;

internal sealed class FakeClaudeAnalyticsCostReportRepository(
    IReadOnlyList<IReadOnlyDictionary<string, object?>> rowsToReturn) : IClaudeAnalyticsCostReportRepository
{
    public FakeClaudeAnalyticsCostReportRepository() : this([])
    {
    }

    public string? ReceivedAnalyticsApiKey { get; private set; }

    public DateRange? ReceivedPeriod { get; private set; }

    /// <summary>What the pull reports as complete; null, the default, is a source that cannot say.</summary>
    public IReadOnlyCollection<DateOnly>? CoveredDays { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = [];

    public IReadOnlyCollection<DateOnly>? UnreliableDays { get; init; }

    /// <summary>Where the pull really started; null, the default, is a source that asked about the whole period.</summary>
    public DateOnly? EffectiveStart { get; init; }

    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryUserCostRowsAsync(
        string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default)
    {
        ReceivedAnalyticsApiKey = analyticsApiKey;
        ReceivedPeriod = period;
        return Task.FromResult(rowsToReturn);
    }

    public async Task<ClaudeCostPull> QueryUserCostPullAsync(
        string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default) =>
        new(await QueryUserCostRowsAsync(analyticsApiKey, period, cancellationToken), CoveredDays, Notes, UnreliableDays, EffectiveStart);
}

/// <summary>A source with only the rows method, as the legacy report is: it relies on the interface's default pull.</summary>
internal sealed class RowsOnlyClaudeCostRepository : IClaudeAnalyticsCostReportRepository
{
    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryUserCostRowsAsync(
        string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>([]);
}
