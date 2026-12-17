using Meterist.Core.Models;

namespace Meterist.Core.Persistence;

/// <summary>What storing a batch of turns inserted, changed, or found already stored.</summary>
public sealed record TurnUpsertResult(int Inserted, int Updated, int Unchanged)
{
    public int Total => Inserted + Updated + Unchanged;
}

/// <summary>
/// Which stored turns to read: a tenant and vendor, optionally narrowed to <paramref name="Since"/> (inclusive) and
/// <paramref name="Until"/> (exclusive), both UTC and compared with the time the vendor logged the turn, one user, or one run label.
/// </summary>
public sealed record TurnQuery(
    string TenantId,
    Guid VendorId,
    DateTime? Since = null,
    DateTime? Until = null,
    string? UserId = null,
    string? RunLabel = null);

/// <summary>
/// Storage for assistant turns. Writing is an upsert by trace ID that never makes a stored turn worse (see
/// <see cref="TurnMerger"/>), and a stored turn is never removed because the vendor's logs aged out, so turns outlive the
/// vendor's retention. The rows hold a user identity and, when capture is on, prompt text: implementations must never log
/// a row, a field or an error message built from either.
/// </summary>
public interface ITurnRepository
{
    /// <summary>
    /// Stores the turns, merging each with what is already stored for its trace ID. A batch with two turns for one trace ID,
    /// a turn for another tenant or vendor, a blank trace, user or app ID, a user ID that is not lowercase, an untraced turn
    /// that has steps, a value longer than its column, or repeated step ordinals is rejected before anything is staged.
    /// </summary>
    Task<TurnUpsertResult> UpsertAsync(
        string tenantId, Guid vendorId, IEnumerable<AssistantTurn> turns, CancellationToken cancellationToken = default);

    /// <summary>The same decisions as <see cref="UpsertAsync"/>, with nothing written. Backs a dry run.</summary>
    Task<TurnUpsertResult> PlanUpsertAsync(
        string tenantId, Guid vendorId, IEnumerable<AssistantTurn> turns, CancellationToken cancellationToken = default);

    /// <summary>The matching turns with their steps, ordered by time then trace ID.</summary>
    Task<IReadOnlyList<AssistantTurn>> QueryAsync(TurnQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the run label on the tenant's turns logged in [<paramref name="since"/>, <paramref name="until"/>), optionally only
    /// one user's. Returns how many were labelled.
    /// </summary>
    Task<int> SetRunLabelAsync(
        string tenantId,
        Guid vendorId,
        DateTime since,
        DateTime until,
        string? userId,
        string label,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// How many turns <see cref="PurgeAsync"/> would affect with the same arguments, so a caller can say so before asking for
    /// confirmation. With <paramref name="textOnly"/> only turns that hold prompt text are counted.
    /// </summary>
    Task<int> CountForPurgeAsync(
        string tenantId,
        Guid vendorId,
        DateTime? before,
        bool textOnly,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the tenant's turns (and their steps), or with <paramref name="textOnly"/> only clears their stored prompt text,
    /// optionally only those logged before <paramref name="before"/> (UTC). Returns how many turns were affected. Clearing the text
    /// is not permanent: a later pull of a turn the vendor can still return puts its prompt back.
    /// </summary>
    Task<int> PurgeAsync(
        string tenantId,
        Guid vendorId,
        DateTime? before,
        bool textOnly,
        CancellationToken cancellationToken = default);
}
