using Meterist.Core.Vendors;

namespace Meterist.Vendors.ClaudeEnterprise;

/// <summary>
/// What one pull of the cost report returned: the rows, and which days they are the complete, current answer for.
/// </summary>
/// <param name="Rows">One row per (actor, product, day) across the period, keyed by <see cref="ClaudeAnalyticsCostRowFields"/>.</param>
/// <param name="CoveredDays">
/// The days the response is known to be complete and fresh for, including days with no rows. Null when the source cannot say
/// (the legacy report, or a test double), which means nothing stored for those days is ever removed. Empty when it could say and
/// no day qualified.
/// </param>
/// <param name="Notes">Plain-language notes for the run output. They name no person.</param>
/// <param name="UnreliableDays">
/// Days whose rows may be short because a row in them could not be read (a missing cost amount, or a row whose day could not be
/// read, which taints its whole window). These days are unknown, not empty: the extractor leaves them out entirely, rows and
/// gap-fill alike, so nothing is written for them (raw rows, daily total, seat fee or per-person rows) and what is stored stays
/// as it was. Null or empty for most pulls.
/// </param>
/// <param name="EffectiveStart">
/// The first day the pull actually asked the API about. Days of the requested period before it were beyond what the API accepts
/// (2026-01-01, or 365 days back) and were not read, so nothing is known about them and they must not be filled in as empty.
/// Null means the whole requested period was asked about.
/// </param>
public sealed record ClaudeCostPull(
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    IReadOnlyCollection<DateOnly>? CoveredDays,
    IReadOnlyList<string> Notes,
    IReadOnlyCollection<DateOnly>? UnreliableDays = null,
    DateOnly? EffectiveStart = null);

/// <summary>
/// Seam between ClaudeEnterpriseSpendExtractor and the Claude Enterprise
/// Analytics API's user_cost_report endpoint, per docs/architecture.md §11:
/// real access on one side (HttpClaudeAnalyticsCostReportRepository), a
/// WireMock.Net stub on the other.
/// </summary>
public interface IClaudeAnalyticsCostReportRepository
{
    /// <summary>
    /// Returns one row per (user, day) across the whole period — internally
    /// chunked into &lt;=31-day windows and paginated within each, since the
    /// underlying API caps a single query's span — keyed by
    /// <see cref="ClaudeAnalyticsCostRowFields"/>.
    /// </summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryUserCostRowsAsync(
        string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same rows, with the days they are complete for. The default knows nothing about completeness, so it reports no covered
    /// days at all and a caller that stores the result only ever inserts or updates; a source that can tell overrides it.
    /// </summary>
    async Task<ClaudeCostPull> QueryUserCostPullAsync(
        string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default) =>
        new(await QueryUserCostRowsAsync(analyticsApiKey, period, cancellationToken).ConfigureAwait(false), null, []);
}
