using Meterist.Core.Models;
using Meterist.Core.Persistence;
using Meterist.Core.Vendors;
using Microsoft.EntityFrameworkCore;

namespace Meterist.Data;

/// <summary>
/// Never logs a record or any of its fields: they include names and emails.
/// </summary>
public sealed class EfUserDailyUsageRepository : IUserDailyUsageRepository
{
    private readonly MeteristDbContext _context;

    public EfUserDailyUsageRepository(MeteristDbContext context)
    {
        _context = context;
    }

    public async Task<UserUsageUpsertResult> UpsertAsync(
        IEnumerable<UserDailyUsageRecord> records, CancellationToken cancellationToken = default)
    {
        var result = await ResolveAsync(records, apply: true, cancellationToken).ConfigureAwait(false);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    public Task<UserUsageUpsertResult> PlanUpsertAsync(
        IEnumerable<UserDailyUsageRecord> records, CancellationToken cancellationToken = default) =>
        ResolveAsync(records, apply: false, cancellationToken);

    public async Task<UserUsageUpsertResult> ReplaceDaysAsync(
        string tenantId,
        Guid vendorId,
        IReadOnlyCollection<DateOnly> coveredDays,
        IEnumerable<UserDailyUsageRecord> records,
        CancellationToken cancellationToken = default)
    {
        var result = await ResolveReplaceAsync(tenantId, vendorId, coveredDays, records, apply: true, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Several vendors and tenants share one context in a run: a failed save must not leave this replace's
            // inserts, edits and removals tracked for the next save to retry.
            foreach (var entry in _context.ChangeTracker.Entries<UserDailyUsageRecord>().ToList())
            {
                if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                {
                    entry.State = EntityState.Detached;
                }
            }

            throw;
        }

        return result;
    }

    public Task<UserUsageUpsertResult> PlanReplaceDaysAsync(
        string tenantId,
        Guid vendorId,
        IReadOnlyCollection<DateOnly> coveredDays,
        IEnumerable<UserDailyUsageRecord> records,
        CancellationToken cancellationToken = default) =>
        ResolveReplaceAsync(tenantId, vendorId, coveredDays, records, apply: false, cancellationToken);

    public async Task<IReadOnlyList<UserDailyUsageRecord>> GetAsync(
        string tenantId, Guid vendorId, DateRange range, CancellationToken cancellationToken = default) =>
        await _context.UserDailyUsageRecords
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.VendorId == vendorId && r.Date >= range.Start && r.Date <= range.End)
            .OrderBy(r => r.Date)
            .ThenBy(r => r.UserId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    // One routine for the real upsert and the dry-run plan, as in EfDailySpendRepository, so a
    // dry run cannot predict something the real run then does not do.
    private async Task<UserUsageUpsertResult> ResolveAsync(
        IEnumerable<UserDailyUsageRecord> records, bool apply, CancellationToken cancellationToken)
    {
        var batch = records.ToList();
        ThrowIfTwoRowsShareAKey(batch);

        var inserted = 0;
        var updated = 0;
        var unchanged = 0;
        var staged = new List<object>();
        var source = apply ? _context.UserDailyUsageRecords : _context.UserDailyUsageRecords.AsNoTracking();

        try
        {
            foreach (var record in batch)
            {
                var existing = await source.FirstOrDefaultAsync(
                    r => r.TenantId == record.TenantId
                        && r.VendorId == record.VendorId
                        && r.Date == record.Date
                        && r.UserId == record.UserId,
                    cancellationToken).ConfigureAwait(false);

                if (existing is null)
                {
                    inserted++;
                    if (apply)
                    {
                        _context.UserDailyUsageRecords.Add(record);
                        staged.Add(record);
                    }
                }
                else if (IsIdentical(existing, record))
                {
                    unchanged++;
                }
                else
                {
                    updated++;
                    if (apply)
                    {
                        _context.Entry(existing).CurrentValues.SetValues(record);
                        staged.Add(existing);
                    }
                }
            }
        }
        catch
        {
            // A failure part-way (a cancelled or failed lookup) must not leave this batch's earlier
            // rows tracked for the next SaveChanges. Only this batch's entries are detached, not
            // whatever else the shared context is tracking.
            foreach (var entity in staged)
            {
                _context.Entry(entity).State = EntityState.Detached;
            }

            throw;
        }

        return new UserUsageUpsertResult(inserted, updated, unchanged);
    }

    // The same routine for the real replace and the dry-run plan, so a dry run cannot predict something the real run then does
    // not do. Rows on a covered day replace what is stored for it; rows on any other day only insert or update.
    private async Task<UserUsageUpsertResult> ResolveReplaceAsync(
        string tenantId,
        Guid vendorId,
        IReadOnlyCollection<DateOnly> coveredDays,
        IEnumerable<UserDailyUsageRecord> records,
        bool apply,
        CancellationToken cancellationToken)
    {
        var batch = records.ToList();
        var covered = coveredDays.ToHashSet();

        // Validate the whole batch before touching the shared context, so a rejected batch stages nothing. The messages name
        // the date only: the user is personal data.
        foreach (var record in batch)
        {
            if (record.TenantId != tenantId || record.VendorId != vendorId)
            {
                throw new InvalidOperationException(
                    "A per-user usage batch holds a row for a different tenant or vendor than the one being replaced.");
            }

            if (string.IsNullOrWhiteSpace(record.UserId))
            {
                throw new InvalidOperationException($"A per-user usage row on {record.Date:yyyy-MM-dd} has no user id.");
            }
        }

        ThrowIfTwoRowsShareAKey(batch);

        var days = covered.Concat(batch.Select(r => r.Date)).ToList();
        if (days.Count == 0)
        {
            return new UserUsageUpsertResult(0, 0, 0, 0);
        }

        var first = days.Min();
        var last = days.Max();

        var query = apply ? _context.UserDailyUsageRecords : _context.UserDailyUsageRecords.AsNoTracking();
        var existing = (await query
                .Where(r => r.TenantId == tenantId && r.VendorId == vendorId && r.Date >= first && r.Date <= last)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .ToDictionary(r => (r.Date, r.UserId));

        var inserted = 0;
        var updated = 0;
        var unchanged = 0;

        foreach (var record in batch)
        {
            if (!existing.Remove((record.Date, record.UserId), out var current))
            {
                inserted++;
                if (apply)
                {
                    _context.UserDailyUsageRecords.Add(record);
                }
            }
            else if (IsIdentical(current, record))
            {
                unchanged++;
            }
            else
            {
                updated++;
                if (apply)
                {
                    _context.Entry(current).CurrentValues.SetValues(record);
                }
            }
        }

        // What is left was stored for a day in the range and is not in the batch. On a covered day the vendor no longer
        // reports it; on any other day nothing says so, and it stays.
        var gone = existing.Where(kv => covered.Contains(kv.Key.Date)).Select(kv => kv.Value).ToList();
        if (apply && gone.Count > 0)
        {
            _context.UserDailyUsageRecords.RemoveRange(gone);
        }

        return new UserUsageUpsertResult(inserted, updated, unchanged, gone.Count);
    }

    // Two rows for one key would make the outcome depend on order (and, on a first insert, violate the unique index), so refuse
    // rather than pick one silently. Done up front, a rejected batch stages nothing for a later SaveChanges on the same
    // context to persist.
    private static void ThrowIfTwoRowsShareAKey(IEnumerable<UserDailyUsageRecord> batch)
    {
        var seen = new HashSet<(string, Guid, DateOnly, string)>();
        foreach (var record in batch)
        {
            if (!seen.Add((record.TenantId, record.VendorId, record.Date, record.UserId)))
            {
                throw new InvalidOperationException(
                    "Per-user usage batch holds more than one row for the same tenant, vendor, date and user "
                    + $"({record.Date:yyyy-MM-dd}); refusing to guess which is right.");
            }
        }
    }

    private static bool IsIdentical(UserDailyUsageRecord a, UserDailyUsageRecord b) =>
        a.UserEmail == b.UserEmail
        && a.UserName == b.UserName
        && a.Amount == b.Amount
        && a.Credits == b.Credits
        && a.Requests == b.Requests
        && a.IsEstimated == b.IsEstimated
        && a.Attribution == b.Attribution;
}
