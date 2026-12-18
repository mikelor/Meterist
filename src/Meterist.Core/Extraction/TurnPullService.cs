using Meterist.Core.Models;
using Meterist.Core.Persistence;
using Meterist.Core.Vendors;
using Microsoft.Extensions.Logging;

namespace Meterist.Core.Extraction;

/// <summary>What a pull read and stored (or, for a dry run, would store). Counts and warnings only: no turn, user, prompt or id.</summary>
public sealed class TurnPullOutcome
{
    public required DateTime Since { get; init; }

    public required DateTime Until { get; init; }

    public required bool DryRun { get; init; }

    public required int TurnCount { get; init; }

    public required TurnFetch Fetch { get; init; }

    public required TurnUpsertResult Stored { get; init; }

    /// <summary>The source's warnings, plus any the service adds.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }
}

/// <summary>
/// Pulls a vendor's assistant turns for a window and stores them: reads through the vendor's <see cref="IVendorTurnSource"/>, upserts
/// by trace id (so a re-pull is safe and a stored turn is never made worse), and reads back what it wrote. Separate from spend
/// extraction and not part of the daily run. The turns hold a user identity and possibly prompt text, so nothing here logs or
/// reports one: counts only.
/// </summary>
public sealed class TurnPullService
{
    private readonly IEnumerable<IVendorTurnSource> _sources;
    private readonly ITurnRepository _repository;
    private readonly ILogger<TurnPullService> _logger;
    private readonly TimeProvider _timeProvider;

    public TurnPullService(
        IEnumerable<IVendorTurnSource> sources,
        ITurnRepository repository,
        ILogger<TurnPullService> logger,
        TimeProvider? timeProvider = null)
    {
        _sources = sources;
        _repository = repository;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <exception cref="InvalidOperationException">
    /// The vendor has no turn source, the window is not one the vendor can serve, the source could not read the window (a rejected
    /// credential, a rate limit, a timeout, a response that is not valid), or what was written could not be read back. Nothing is
    /// stored from a window that could not be read in full. The message never carries a turn.
    /// </exception>
    public async Task<TurnPullOutcome> PullAsync(
        string tenantId,
        Guid vendorId,
        DateTime since,
        DateTime until,
        string? runLabel,
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        var source = _sources.FirstOrDefault(s => s.VendorId == vendorId)
            ?? throw new InvalidOperationException(
                $"{VendorCatalog.FindById(vendorId)?.DisplayName ?? vendorId.ToString()} has no assistant-turn source, so there is nothing to pull.");

        TurnPullWindow.Validate(since, until, _timeProvider.GetUtcNow().UtcDateTime);

        if (!string.IsNullOrWhiteSpace(runLabel) && runLabel.Trim().Length > 128)
        {
            throw new InvalidOperationException("The run label is longer than the 128 characters a label may have.");
        }

        TurnFetch fetch;
        try
        {
            fetch = await source.FetchTurnsAsync(tenantId, since, until, runLabel, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not InvalidOperationException
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // Everything that can go wrong talking to the vendor (HTTP 429 or 5xx, a timeout, an open circuit breaker) is an
            // expected failure of this command. Only the type is reported: what a vendor error carries is not known to be free of
            // turn data, and the sources' own messages (InvalidOperationException) are written not to carry any.
            throw new InvalidOperationException(
                $"The {VendorCatalog.FindById(vendorId)?.DisplayName ?? "vendor"} turn read failed ({ex.GetType().Name}); nothing was stored.", ex);
        }

        var turns = fetch.Turns;
        var stored = dryRun
            ? await _repository.PlanUpsertAsync(tenantId, vendorId, turns, cancellationToken).ConfigureAwait(false)
            : await _repository.UpsertAsync(tenantId, vendorId, turns, cancellationToken).ConfigureAwait(false);

        // Read back what was just written, as extraction does for daily records (issue #64): a success message alone is not proof.
        if (!dryRun && turns.Count > 0)
        {
            await VerifyPersistedAsync(tenantId, vendorId, since, until, turns, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogDebug(
            "Turn pull for tenant '{TenantId}': {Verb} {Count} turn(s) ({Inserted} new, {Updated} updated, {Unchanged} unchanged).",
            tenantId, dryRun ? "would store" : "stored", turns.Count, stored.Inserted, stored.Updated, stored.Unchanged);

        var warnings = new List<string>(fetch.Warnings);
        if (turns.Count > 0 && fetch.UntracedTurns == turns.Count)
        {
            warnings.Add("None of the turns had model-call data, so their calls and tokens are unknown. Cloud Trace may hold no model-call span for them (traces can be sampled, may not have arrived yet, or may carry no model call).");
        }

        return new TurnPullOutcome
        {
            Since = since,
            Until = until,
            DryRun = dryRun,
            TurnCount = turns.Count,
            Fetch = fetch,
            Stored = stored,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// The window a pull would cover given the two optional ends, checked against the vendor's retention. A convenience over
    /// <see cref="TurnPullWindow.ResolveForPull"/> that uses this service's clock.
    /// </summary>
    public (DateTime Since, DateTime Until) ResolveWindow(string? since, string? until) =>
        TurnPullWindow.ResolveForPull(since, until, _timeProvider.GetUtcNow().UtcDateTime);

    public DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    /// <exception cref="InvalidOperationException">A turn that was written cannot be read back. Names how many, never which.</exception>
    private async Task VerifyPersistedAsync(
        string tenantId, Guid vendorId, DateTime since, DateTime until, IReadOnlyList<AssistantTurn> turns, CancellationToken cancellationToken)
    {
        // A stored turn keeps the time it was first stored with, which a later read can disagree with by a little (a repeated log entry
        // with a slightly different time), so the query is wider than the turns just read: the window and a day either side.
        var first = new[] { since, turns.Min(t => t.OccurredAt) }.Min().AddDays(-1);
        var last = new[] { until, turns.Max(t => t.OccurredAt) }.Max().AddDays(1);
        var stored = (await _repository
                .QueryAsync(new TurnQuery(tenantId, vendorId, first, last), cancellationToken)
                .ConfigureAwait(false))
            .Select(t => t.TraceId)
            .ToHashSet(StringComparer.Ordinal);

        var missing = turns.Count(t => !stored.Contains(t.TraceId));
        if (missing == 0)
        {
            return;
        }

        _logger.LogError("Turn pull for tenant '{TenantId}': {Missing} turn(s) could not be read back after being written.", tenantId, missing);
        throw new InvalidOperationException(
            $"The pull reported success but could not read back {missing} of {turns.Count} turn(s) after writing them, so they were not saved. "
            + "Do not trust this window; run it again and check the database file and its permissions.");
    }
}
