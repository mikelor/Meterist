using Meterist.Core.Secrets;
using Meterist.Core.Vendors;
using Microsoft.Extensions.Logging;

namespace Meterist.Vendors.ClaudeEnterprise;

/// <summary>
/// Claude Enterprise via the Claude Enterprise Analytics API's
/// user_cost_report endpoint — see docs/vendor-integration-reference.md for
/// setup/schema detail.
/// </summary>
public sealed class ClaudeEnterpriseSpendExtractor : IVendorSpendExtractor
{
    private readonly ISecretStore _secretStore;
    private readonly IClaudeAnalyticsCostReportRepository _costReportRepository;
    private readonly ILogger<ClaudeEnterpriseSpendExtractor> _logger;

    public ClaudeEnterpriseSpendExtractor(
        ISecretStore secretStore,
        IClaudeAnalyticsCostReportRepository costReportRepository,
        ILogger<ClaudeEnterpriseSpendExtractor> logger)
    {
        _secretStore = secretStore;
        _costReportRepository = costReportRepository;
        _logger = logger;
    }

    public Guid VendorId => VendorCatalog.ClaudeEnterprise.Id;

    // True because the API *can* return overage — but only for tenants that have
    // "usage credits" enabled. A seat-based tenant without that toggle has no
    // overage concept at all (hard usage cap), so a $0 result is expected, not
    // a broken integration — there's no API field indicating which kind of
    // plan a tenant is on, so this can't be checked/branched on in code.
    public bool SupportsOverage => true;

    // Real vendor-reported per-user dollar cost (actor.user_id/email/name).
    public bool SupportsPerUserBreakdown => true;

    // The Analytics API's revision window means a later pull legitimately
    // updates recent data -- re-extraction should always overwrite. The same
    // goes for the per-person rows: see RawVendorSpendData.CoveredDays.
    public bool RequiresMonotonicUsage => false;

    public async Task<RawVendorSpendData> ExtractAsync(
        string tenantId,
        DateRange period,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Starting Claude Enterprise extraction for tenant '{TenantId}', {PeriodStart} to {PeriodEnd}.",
            tenantId, period.Start, period.End);

        var analyticsApiKey = await LoadAnalyticsApiKeyAsync(tenantId, cancellationToken).ConfigureAwait(false);

        var pull = await _costReportRepository
            .QueryUserCostPullAsync(analyticsApiKey, period, cancellationToken)
            .ConfigureAwait(false);
        var rows = pull.Rows;

        // Days with a cost row that could not be read are unknown, not empty: a missing amount comes back as a zero-dollar row,
        // and a row whose day cannot be read leaves every day in its window short of it. Claude's daily records are
        // overwritten on every pull, so either would replace a real stored total with less. Those days are left out of the
        // pull entirely, rows and gap-fill alike: nothing is written for them (raw rows, daily total, seat fee or per-person
        // rows) and what is stored stays as it was, until a clean pull reads them.
        var unreliable = (pull.UnreliableDays ?? []).ToHashSet();
        var usableRows = unreliable.Count == 0
            ? rows
            : rows.Where(row => !unreliable.Contains((DateOnly)row[ClaudeAnalyticsCostRowFields.RecordDate]!)).ToList();

        var recordsByDate = usableRows
            .GroupBy(row => (DateOnly)row[ClaudeAnalyticsCostRowFields.RecordDate]!)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<IReadOnlyDictionary<string, object?>>)group.ToList());

        // A day with zero usage-credit activity returns no rows at all from the
        // Analytics API — without this, that day would never reach the
        // normalizer, silently dropping its SeatFee too (seats accrue daily
        // regardless of usage). Every day the API was asked about needs a key.
        //
        // Not the days before the pull's effective start: the API accepts nothing earlier than 2026-01-01 or 365 days
        // back, so those days were never read. Filling them in as empty would store a $0 day (and a seat fee) over a real
        // stored total, which is how a --from before the limit used to erase history. They get no key at all, so they never
        // reach the upsert (the same rule as ChatGPT's retention clamp).
        var firstDayAsked = pull.EffectiveStart ?? period.Start;
        foreach (var date in period.EnumerateDays().Where(d => d >= firstDayAsked && !unreliable.Contains(d)))
        {
            recordsByDate.TryAdd(date, Array.Empty<IReadOnlyDictionary<string, object?>>());
        }

        if (unreliable.Count > 0)
        {
            _logger.LogWarning(
                "Claude Enterprise tenant '{TenantId}': {Count} day(s) had a cost row that could not be read, so nothing was "
                + "written for them (no daily total, seat fee or per-person rows) and what is stored for them was left as it was.",
                tenantId, unreliable.Count);
        }

        _logger.LogDebug(
            "Claude Enterprise extraction for tenant '{TenantId}' grouped {RowCount} row(s) into {DayCount} day(s).",
            tenantId, usableRows.Count, recordsByDate.Count);

        return new RawVendorSpendData
        {
            VendorId = VendorId,
            TenantId = tenantId,
            Period = period,
            RecordsByDate = recordsByDate,
            CoveredDays = pull.CoveredDays,
            HeldBackDays = unreliable.Order().ToList(),
            Notes = pull.Notes,
        };
    }

    private async Task<string> LoadAnalyticsApiKeyAsync(string tenantId, CancellationToken cancellationToken)
    {
        var analyticsApiKey = await _secretStore
            .GetCredentialAsync(tenantId, VendorId, cancellationToken)
            .ConfigureAwait(false);

        // A missing credential is a configuration problem, not "no spend this
        // period" — fail loudly rather than let it look like an
        // empty-but-successful extraction.
        if (string.IsNullOrWhiteSpace(analyticsApiKey))
        {
            throw new InvalidOperationException(
                $"No Claude Enterprise credential configured for tenant '{tenantId}'.");
        }

        return analyticsApiKey;
    }
}
