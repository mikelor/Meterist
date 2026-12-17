using Meterist.Core.Vendors;

namespace Meterist.Core.Reporting;

/// <summary>Everything a report renderer needs, already aggregated and bucketed.</summary>
public sealed class ReportData
{
    public required DateRange Period { get; init; }

    public required DateOnly WeekAnchor { get; init; }

    /// <summary>
    /// What the spend table is grouped by. The projections and the manifest stay weekly whatever this is, so the figures
    /// in them do not change with the choice.
    /// </summary>
    public AggregationPeriod Aggregation { get; init; } = AggregationPeriod.Week;

    public required IReadOnlyList<TenantReportData> Tenants { get; init; }

    public required DateTime GeneratedAt { get; init; }

    /// <summary>
    /// The opt-in model-usage summaries (counts of which models answered assistant turns), one per tenant that has turns, or null when the
    /// report was not asked for them. Not part of the manifest, so it never affects a report diff.
    /// </summary>
    public IReadOnlyList<ModelUsageSummary>? ModelUsage { get; init; }

    /// <summary>The same report with the model-usage summaries added.</summary>
    public ReportData WithModelUsage(IReadOnlyList<ModelUsageSummary> modelUsage) => new()
    {
        Period = Period,
        WeekAnchor = WeekAnchor,
        Aggregation = Aggregation,
        Tenants = Tenants,
        GeneratedAt = GeneratedAt,
        ModelUsage = modelUsage,
    };
}
