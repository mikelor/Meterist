using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meterist.Core.Vendors;
using Microsoft.Extensions.Logging;

namespace Meterist.Vendors.ClaudeEnterprise;

/// <summary>
/// Claude Enterprise cost through the newer Usage and Cost Analytics API
/// (<c>GET /v1/organizations/analytics/cost</c>, beta), grouped by actor and product. The default
/// source for the Claude Enterprise adapter; <see cref="HttpClaudeAnalyticsCostReportRepository"/>
/// (the legacy <c>user_cost_report</c>) remains behind the
/// <see cref="ClaudeEnterpriseOptions.UseLegacyCostReport"/> setting.
/// <para>
/// Live-tested 2026-11-20 against two tenants (docs/vendor-integration-reference.md, spike #21): for a
/// full closed month the daily totals equalled the legacy report to the cent, the existing Analytics
/// key works with the beta header, and the header is mandatory (the same URL is a 404 without it).
/// </para>
/// <para>
/// Differences from the legacy report that this class handles: <c>time_bucket_width</c> (no default),
/// <c>ending_at</c> mandatory once a bucket width is set, bracketed repeated <c>group_by[]</c>, the
/// actor's email arrives as <c>email_address</c>, and buckets with no usage produce no row (the
/// extractor zero-fills days). Every actor is requested, not only people, so the daily total counts all
/// cost; each row keeps the actor type so per-user reporting can tell a person from anything else.
/// </para>
/// <para>
/// <c>requests</c> comes from the cost rows themselves (<c>cost.requests</c>), which the spike found
/// equal to the usage endpoint's count, so no second API call is needed. On a seat-based plan the cost
/// is usage credits only and is near zero by design, while requests count seat-covered activity too.
/// </para>
/// </summary>
public sealed class HttpClaudeAnalyticsCostRepository : IClaudeAnalyticsCostReportRepository
{
    public const string BetaHeaderValue = "analytics-usage-cost-2026-08-24";

    private const string AnthropicVersion = "2023-06-01";

    // A request spans at most 31 days, distinct from page-size pagination.
    private const int MaxWindowSpanDays = 31;

    private const int PageLimit = 1000;

    // Backstops against a loop that never ends. Reaching one throws rather than returning what was
    // read so far: a silently truncated result would look like days with less spend.
    private const int MaxWindows = 1000;
    private const int MaxPagesPerWindow = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new();

    private readonly HttpClient _client;
    private readonly ILogger<HttpClaudeAnalyticsCostRepository> _logger;

    public HttpClaudeAnalyticsCostRepository(HttpClient client, ILogger<HttpClaudeAnalyticsCostRepository> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryUserCostRowsAsync(
        string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default) =>
        (await QueryUserCostPullAsync(analyticsApiKey, period, cancellationToken).ConfigureAwait(false)).Rows;

    /// <summary>
    /// The rows plus the days they are complete for. Anthropic revises recent cost after the fact (usage first reported with no
    /// actor or product is later given one, and November and December 2026 were restated), so a stored per-person row can
    /// outlive the report that produced it. A day counts as covered when the window that holds it came back whole (a
    /// <c>data</c> list on every page and every row readable) and <c>data_refreshed_at</c> is after the day ended. A day that
    /// has not ended by then, or that sits in a window that did not come back whole, is left out so nothing is removed on
    /// the strength of it. A window with no data has a null <c>data_refreshed_at</c> and so cannot be shown fresh either.
    /// </summary>
    public async Task<ClaudeCostPull> QueryUserCostPullAsync(
        string analyticsApiKey, DateRange period, CancellationToken cancellationToken = default)
    {
        // "starting_at ... must be within last 365 days, no earlier than 2026-01-01T00:00:00Z".
        var earliestAllowed = ClaudeAnalyticsLookback.EarliestAllowedStart(DateTime.UtcNow);

        var effectiveStart = period.Start;
        if (effectiveStart < earliestAllowed)
        {
            _logger.LogWarning(
                "Requested Claude Enterprise analytics period start {RequestedStart} is older than what the "
                + "API allows, clamping to {EffectiveStart}. Older days will be missing from this pull.",
                period.Start, earliestAllowed);
            effectiveStart = earliestAllowed;
        }

        var rows = new List<IReadOnlyDictionary<string, object?>>();
        var covered = new HashSet<DateOnly>();
        var unreliable = new HashSet<DateOnly>();
        var windowStart = effectiveStart;
        var periodEndExclusive = period.End.AddDays(1);
        DateTimeOffset? oldestRefresh = null;
        var incompleteWindows = 0;

        for (var windowIndex = 0; windowStart <= period.End; windowIndex++)
        {
            if (windowIndex >= MaxWindows)
            {
                throw new InvalidOperationException(
                    $"Claude Enterprise analytics cost was still stepping through windows after {MaxWindows}; "
                    + "refusing to return a partial result.");
            }

            var windowEndExclusive = windowStart.AddDays(MaxWindowSpanDays);
            var actualEndingAt = windowEndExclusive < periodEndExclusive ? windowEndExclusive : periodEndExclusive;

            var window = await QueryWindowAsync(analyticsApiKey, windowStart, actualEndingAt, rows, cancellationToken)
                .ConfigureAwait(false);

            if (window.Incomplete)
            {
                incompleteWindows++;
            }

            if (window.OldestRefresh is { } refreshed && (oldestRefresh is null || refreshed < oldestRefresh))
            {
                oldestRefresh = refreshed;
            }

            AddCoveredDays(covered, windowStart, actualEndingAt, window);
            AddUnreliableDays(unreliable, windowStart, actualEndingAt, window);

            windowStart = windowStart.AddDays(MaxWindowSpanDays);
        }

        _logger.LogDebug(
            "Claude Enterprise analytics cost returned {RowCount} (actor, product, day) row(s) for {PeriodStart} to {PeriodEnd}, "
            + "complete and fresh for {CoveredDays} day(s), {UnreliableDays} day(s) held back.",
            rows.Count, period.Start, period.End, covered.Count, unreliable.Count);

        return new ClaudeCostPull(
            rows, covered, DescribeCoverage(period, effectiveStart, covered.Count, oldestRefresh, incompleteWindows, unreliable.Count),
            unreliable, effectiveStart);
    }

    // Days whose rows may be partial because a row in them could not be read: a row with no cost amount (its day is known) or
    // one whose day could not be read at all (any day in the window might be the one). Unknown, not empty: the extractor leaves
    // them out entirely, since a partial or zero day would overwrite a good stored one with less.
    private static void AddUnreliableDays(
        HashSet<DateOnly> unreliable, DateOnly windowStart, DateOnly windowEndExclusive, WindowOutcome window)
    {
        unreliable.UnionWith(window.UnreadableDays);

        if (window.Damaged)
        {
            for (var day = windowStart; day < windowEndExclusive; day = day.AddDays(1))
            {
                unreliable.Add(day);
            }
        }
    }

    // Days in the window whose whole UTC day ended before the data was last refreshed, in a window that came back whole.
    private static void AddCoveredDays(HashSet<DateOnly> covered, DateOnly windowStart, DateOnly windowEndExclusive, WindowOutcome window)
    {
        if (window.Incomplete || window.OldestRefresh is not { } refreshed)
        {
            return;
        }

        for (var day = windowStart; day < windowEndExclusive; day = day.AddDays(1))
        {
            var dayEnded = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            if (dayEnded <= refreshed && !window.UnreadableDays.Contains(day))
            {
                covered.Add(day);
            }
        }
    }

    // A note for the run output: how far the replace went, and why anything was left as stored. It names no person.
    private static IReadOnlyList<string> DescribeCoverage(
        DateRange period, DateOnly effectiveStart, int coveredCount, DateTimeOffset? oldestRefresh, int incompleteWindows,
        int unreliableCount)
    {
        var requested = effectiveStart > period.End ? 0 : period.End.DayNumber - effectiveStart.DayNumber + 1;
        var leftAsStored = requested - coveredCount;

        // The oldest refresh time among the 31-day windows, not "refreshed through": an old, settled window can keep an old time
        // while the newest one was refreshed just now, and each window is judged on its own.
        var note = oldestRefresh is { } refreshed
            ? $"Claude Enterprise report: oldest window last refreshed {refreshed.UtcDateTime:yyyy-MM-dd HH:mm}Z; per-person rows replaced for {coveredCount} day(s)"
            : $"Claude Enterprise report gave no refresh time; per-person rows replaced for {coveredCount} day(s)";

        if (leftAsStored > 0)
        {
            note += $", {leftAsStored} day(s) left as stored (not yet refreshed past the day";
            note += incompleteWindows > 0
                ? $", or in {incompleteWindows} window(s) that did not come back whole)"
                : ")";
        }

        if (unreliableCount > 0)
        {
            note += $"; {unreliableCount} day(s) held back because a cost row could not be read: nothing was written for them "
                + "(no daily total, seat fee or per-person rows) and what is stored was left as it was";
        }

        return ClaudeAnalyticsLookback.DescribeSkippedDays(period, effectiveStart) is { } skipped ? [note, skipped] : [note];
    }

    private async Task<WindowOutcome> QueryWindowAsync(
        string analyticsApiKey,
        DateOnly windowStart,
        DateOnly windowEndExclusive,
        List<IReadOnlyDictionary<string, object?>> rows,
        CancellationToken cancellationToken)
    {
        var outcome = new WindowOutcome();

        var startingAt = FormatTimestamp(windowStart.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var endingAt = FormatTimestamp(windowEndExclusive.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));

        // Cursors are bound to the query that issued them, so every page repeats the same parameters.
        var baseUrl = "v1/organizations/analytics/cost"
            + $"?starting_at={Uri.EscapeDataString(startingAt)}&ending_at={Uri.EscapeDataString(endingAt)}"
            + $"&time_bucket_width=1d&group_by%5B%5D=actor&group_by%5B%5D=product&limit={PageLimit}";

        string? page = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);

        for (var pageIndex = 0; pageIndex < MaxPagesPerWindow; pageIndex++)
        {
            var url = page is null ? baseUrl : $"{baseUrl}&page={Uri.EscapeDataString(page)}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("anthropic-version", AnthropicVersion);
            request.Headers.Add("anthropic-beta", BetaHeaderValue);
            request.Headers.Add("x-api-key", analyticsApiKey);

            _logger.LogDebug("Querying Claude Enterprise analytics cost: {Url}", url);

            using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            ThrowIfNotSuccess(response);

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var report = JsonSerializer.Deserialize<CostReportDto>(body, JsonOptions)
                ?? throw new InvalidOperationException(
                    "Claude Enterprise analytics cost response deserialized to null.");

            // A response with no data list at all is not the same as an empty one: nothing says the window is complete.
            if (report.Data is null)
            {
                outcome.Incomplete = true;
            }

            NoteRefresh(outcome, report.DataRefreshedAt, report.Data?.Count ?? 0);

            foreach (var row in report.Data ?? [])
            {
                // DateOnly.TryParse rejects a full ISO datetime with a time/"Z" part, so parse as a
                // DateTime first and take the date (the same pitfall as the other Claude endpoints).
                if (row.StartingAt is null || !DateTime.TryParse(
                        row.StartingAt, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var startingAtUtc))
                {
                    // Left out of the rows as before, but no longer silently. Its day is unknown, so any day in the window may
                    // be short of this row's cost: the window replaces nothing, and every day in it is reported as unreliable.
                    outcome.Incomplete = true;
                    outcome.Damaged = true;
                    _logger.LogWarning(
                        "Claude Enterprise analytics cost returned a row with a missing or unreadable starting_at; "
                        + "nothing will be written for the days of the window starting {WindowStart}.",
                        windowStart);
                    continue;
                }

                var rowDate = DateOnly.FromDateTime(startingAtUtc);
                if (row.Cost?.Amount is null)
                {
                    // Still returned as a zero-dollar row, but the cost is unknown, so that day is reported as unreliable and the
                    // extractor leaves it out entirely rather than storing the zero over a real figure.
                    outcome.UnreadableDays.Add(rowDate);
                }

                var actor = row.Group?.Actor;
                rows.Add(new Dictionary<string, object?>
                {
                    [ClaudeAnalyticsCostRowFields.RecordDate] = rowDate,
                    // "amount" is a decimal string in cents, so dividing by 100 is load-bearing.
                    [ClaudeAnalyticsCostRowFields.AmountUsd] = ParseAmountCentsToDollars(row.Cost?.Amount),
                    [ClaudeAnalyticsCostRowFields.UserId] = actor?.UserId,
                    [ClaudeAnalyticsCostRowFields.UserEmail] = actor?.EmailAddress,
                    [ClaudeAnalyticsCostRowFields.UserName] = actor?.Name,
                    [ClaudeAnalyticsCostRowFields.Product] = row.Group?.Product,
                    [ClaudeAnalyticsCostRowFields.Requests] = row.Cost?.Requests,
                    [ClaudeAnalyticsCostRowFields.ActorType] = actor?.Type,
                    [ClaudeAnalyticsCostRowFields.ActorDeleted] = actor?.Deleted,
                });
            }

            if (!report.HasMore)
            {
                return outcome;
            }

            // Checked before another request goes out: a blank cursor would be sent as an empty
            // page parameter, and a repeated one means the server is looping. Either way the result
            // would be incomplete or never end, and a partial month must not read as a successful one.
            if (string.IsNullOrWhiteSpace(report.NextPage))
            {
                throw new InvalidOperationException(
                    "Claude Enterprise analytics cost reported has_more but gave a missing or blank next_page cursor; "
                    + "refusing to return a partial result.");
            }

            if (!seenCursors.Add(report.NextPage))
            {
                throw new InvalidOperationException(
                    "Claude Enterprise analytics cost returned a next_page cursor it had already returned; "
                    + "refusing to loop and returning no partial result.");
            }

            page = report.NextPage;
        }

        throw new InvalidOperationException(
            $"Claude Enterprise analytics cost was still paginating after {MaxPagesPerWindow} pages for one window; "
            + "refusing to return a partial result.");
    }

    private static void ThrowIfNotSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // The beta header is always sent, so a 404 means the beta changed or ended, not a missing header.
            throw new InvalidOperationException(
                "The Claude analytics cost endpoint returned 404. It is a beta endpoint "
                + $"(anthropic-beta: {BetaHeaderValue}), so this may mean the beta has changed or ended. "
                + $"Set {ClaudeEnterpriseOptions.ConfigurationSection}:UseLegacyCostReport to true to use the legacy "
                + "user_cost_report endpoint instead.");
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                $"The Claude analytics cost endpoint returned {(int)response.StatusCode}. Check that the Analytics API "
                + "key is valid and has the read:analytics scope.");
        }

        response.EnsureSuccessStatusCode();
    }

    // data_refreshed_at is null, with an empty data list, when the window has no data; it says nothing about freshness then. A
    // page that has rows but no usable refresh time cannot be shown fresh at all, so it makes the window incomplete.
    private static void NoteRefresh(WindowOutcome outcome, string? dataRefreshedAt, int rowCount)
    {
        if (string.IsNullOrWhiteSpace(dataRefreshedAt))
        {
            if (rowCount > 0)
            {
                outcome.Incomplete = true;
            }

            return;
        }

        if (!DateTimeOffset.TryParse(
                dataRefreshedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var refreshed))
        {
            outcome.Incomplete = true;
            return;
        }

        if (outcome.OldestRefresh is null || refreshed < outcome.OldestRefresh)
        {
            outcome.OldestRefresh = refreshed;
        }
    }

    private static decimal ParseAmountCentsToDollars(string? amount) =>
        amount is null ? 0m : decimal.Parse(amount, NumberStyles.Number, CultureInfo.InvariantCulture) / 100m;

    private static string FormatTimestamp(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ssZ");

    // What one window's pages said about how far to trust them.
    private sealed class WindowOutcome
    {
        /// <summary>The oldest data_refreshed_at across the window's pages; null when none gave a usable one.</summary>
        public DateTimeOffset? OldestRefresh { get; set; }

        /// <summary>True when a page had no data list, a row could not be read, or a page with rows had no usable refresh time.</summary>
        public bool Incomplete { get; set; }

        /// <summary>True when a row's day could not be read, so any day in the window might be missing that row's cost.</summary>
        public bool Damaged { get; set; }

        /// <summary>Days with a row whose cost amount was missing: still returned as zero, but the day is unknown, not trusted.</summary>
        public HashSet<DateOnly> UnreadableDays { get; } = [];
    }

    private sealed class CostReportDto
    {
        [JsonPropertyName("data")]
        public List<CostRowDto>? Data { get; set; }

        [JsonPropertyName("data_refreshed_at")]
        public string? DataRefreshedAt { get; set; }

        [JsonPropertyName("has_more")]
        public bool HasMore { get; set; }

        [JsonPropertyName("next_page")]
        public string? NextPage { get; set; }
    }

    private sealed class CostRowDto
    {
        [JsonPropertyName("starting_at")]
        public string? StartingAt { get; set; }

        [JsonPropertyName("group")]
        public GroupDto? Group { get; set; }

        [JsonPropertyName("cost")]
        public CostDto? Cost { get; set; }
    }

    private sealed class GroupDto
    {
        [JsonPropertyName("actor")]
        public ActorDto? Actor { get; set; }

        [JsonPropertyName("product")]
        public string? Product { get; set; }
    }

    private sealed class CostDto
    {
        [JsonPropertyName("amount")]
        public string? Amount { get; set; }

        [JsonPropertyName("requests")]
        public long? Requests { get; set; }
    }

    private sealed class ActorDto
    {
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("user_id")]
        public string? UserId { get; set; }

        [JsonPropertyName("email_address")]
        public string? EmailAddress { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("deleted")]
        public bool? Deleted { get; set; }
    }
}
