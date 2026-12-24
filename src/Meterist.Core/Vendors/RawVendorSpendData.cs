namespace Meterist.Core.Vendors;

/// <summary>
/// Vendor-native records prior to normalization, structurally grouped by
/// calendar day — daily is the raw-storage grain by construction here, not a
/// convention each vendor extractor has to remember to follow. Deliberately
/// shaped as loose key/value records rather than a vendor-specific type,
/// since the four v1 vendors return wildly different native shapes
/// (Analytics API JSON, Admin API JSON, unified Cost API JSON, BigQuery
/// rows) — <see cref="IVendorSpendNormalizer"/> implementations interpret
/// the keys they know about.
/// </summary>
public sealed class RawVendorSpendData
{
    public required Guid VendorId { get; init; }

    public required string TenantId { get; init; }

    public required DateRange Period { get; init; }

    public required IReadOnlyDictionary<DateOnly, IReadOnlyList<IReadOnlyDictionary<string, object?>>> RecordsByDate { get; init; }

    /// <summary>
    /// For vendors with more than one data source: the source this pull treated
    /// as the source of record (a <see cref="Models.DailySpendSources"/> value).
    /// It labels days that came back with no rows at all, which otherwise carry
    /// nothing to say where "no usage" was learned from. Null for single-source vendors.
    /// </summary>
    public string? PrimarySource { get; init; }

    /// <summary>
    /// Plain-language notes the run output should carry about how this pull was made, such as an optional cross-check that
    /// was skipped, narrowed or failed. They name no person. Empty for most pulls.
    /// </summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>
    /// For a vendor that revises recent per-person rows: the days this pull returned in full and fresh enough to be the complete,
    /// current list. Per-person rows stored for these days that the pull no longer returns are removed (a cost first reported
    /// with no person and later given to one would otherwise be counted twice). Null means the vendor did not say, so nothing is
    /// ever removed and rows are only inserted or updated. A day with no rows can be in the set; that says it was empty.
    /// </summary>
    public IReadOnlyCollection<DateOnly>? CoveredDays { get; init; }

    /// <summary>
    /// Days the vendor's response could not be trusted for because a row in them could not be read (see
    /// docs/architecture.md section 5.5). They are not in <see cref="RecordsByDate"/> at all: nothing is written for them and what
    /// is stored stays as it was. This is the report of that, so the run can say so loudly (a warning, an exit code, a scheduled-run
    /// code) instead of looking like a clean success. Empty for most pulls.
    /// </summary>
    public IReadOnlyCollection<DateOnly> HeldBackDays { get; init; } = [];
}
