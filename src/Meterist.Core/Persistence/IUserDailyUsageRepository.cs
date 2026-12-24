using Meterist.Core.Models;
using Meterist.Core.Vendors;

namespace Meterist.Core.Persistence;

/// <summary>
/// How many rows a write inserted, replaced, or found already identical, and, for a replace of covered days, how many stored
/// rows it removed because the vendor no longer returns them. <see cref="Total"/> is the rows in the batch (what is stored
/// afterwards for the days it touched), so it leaves removed rows out.
/// </summary>
public sealed record UserUsageUpsertResult(int Inserted, int Updated, int Unchanged, int Removed = 0)
{
    public int Total => Inserted + Updated + Unchanged;
}

/// <summary>
/// Per-user daily usage storage. Storing a user-day already stored and a brand new one are the same
/// code path: an upsert against the natural (TenantId, VendorId, Date, UserId) key. A vendor that revises
/// recent days (Claude Enterprise reassigns cost from "no actor" to a person) is stored with
/// <see cref="ReplaceDaysAsync"/> instead, for the days its response is known to be complete.
/// <para>
/// The rows contain names and emails; implementations must not log them (see
/// <see cref="UserDailyUsageRecord"/>).
/// </para>
/// </summary>
public interface IUserDailyUsageRepository
{
    /// <summary>
    /// Inserts new user-days and replaces every field of existing ones. Rows that are not in the
    /// input are left alone: a re-pull that no longer lists a user does not delete the stored day,
    /// because the vendors only return users with usage and an absent row may be a window edge.
    /// </summary>
    Task<UserUsageUpsertResult> UpsertAsync(
        IEnumerable<UserDailyUsageRecord> records,
        CancellationToken cancellationToken = default);

    /// <summary>The same decisions as <see cref="UpsertAsync"/>, with nothing written. Backs a dry run.</summary>
    Task<UserUsageUpsertResult> PlanUpsertAsync(
        IEnumerable<UserDailyUsageRecord> records,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes the stored rows for <paramref name="coveredDays"/> exactly the rows in <paramref name="records"/> that fall on those
    /// days: a stored row for a covered day that is not in the batch is removed, because the vendor revises recent days (a cost
    /// first reported with no person is later given to one) and the old row would otherwise be counted twice.
    /// <para>
    /// Rows in the batch dated on any other day are upserted and never remove anything, since a response that is not known to be
    /// complete for a day cannot show that a stored row for it is gone. Days that are neither covered nor in the batch are not
    /// touched, and neither are other tenants or vendors. One save, so a failure leaves nothing half-replaced. A batch with a row
    /// for another tenant or vendor, a row with no user id, or two rows for one key is rejected before anything is staged.
    /// </para>
    /// </summary>
    Task<UserUsageUpsertResult> ReplaceDaysAsync(
        string tenantId,
        Guid vendorId,
        IReadOnlyCollection<DateOnly> coveredDays,
        IEnumerable<UserDailyUsageRecord> records,
        CancellationToken cancellationToken = default);

    /// <summary>The same decisions as <see cref="ReplaceDaysAsync"/>, with nothing written. Backs a dry run.</summary>
    Task<UserUsageUpsertResult> PlanReplaceDaysAsync(
        string tenantId,
        Guid vendorId,
        IReadOnlyCollection<DateOnly> coveredDays,
        IEnumerable<UserDailyUsageRecord> records,
        CancellationToken cancellationToken = default);

    /// <summary>All stored user-days for the tenant and vendor in the period, ordered by date then user.</summary>
    Task<IReadOnlyList<UserDailyUsageRecord>> GetAsync(
        string tenantId,
        Guid vendorId,
        DateRange range,
        CancellationToken cancellationToken = default);
}
