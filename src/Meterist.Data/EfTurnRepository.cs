using Meterist.Core.Models;
using Meterist.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Meterist.Data;

/// <summary>
/// Never logs a row, a field, or an error message built from one: rows hold a user identity and, when capture is on, prompt text.
/// </summary>
public sealed class EfTurnRepository : ITurnRepository
{
    // SQLite allows many bound parameters, but chunking keeps the IN list well under any limit.
    private const int ChunkSize = 400;

    // The column limits in MeteristDbContext. SQLite ignores them; a server database would not, so they are held here too.
    private const int MaxTraceId = 128;
    private const int MaxLogInsertId = 128;
    private const int MaxSessionId = 256;
    private const int MaxAppId = 256;
    private const int MaxUserId = 256;
    private const int MaxEmail = 320;
    private const int MaxModel = 128;
    private const int MaxAnswerState = 64;
    private const int MaxRunLabel = 128;
    private const int MaxStepName = 256;

    private readonly MeteristDbContext _context;

    public EfTurnRepository(MeteristDbContext context)
    {
        _context = context;
    }

    public async Task<TurnUpsertResult> UpsertAsync(
        string tenantId, Guid vendorId, IEnumerable<AssistantTurn> turns, CancellationToken cancellationToken = default)
    {
        var result = await ResolveAsync(tenantId, vendorId, turns, apply: true, cancellationToken).ConfigureAwait(false);

        try
        {
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Several vendors and tenants can share one context in a run: a failed save must not leave its rows tracked for the
            // next save to retry. Every turn and step is detached whatever its state: a change to the steps alone leaves the
            // turn itself unchanged but its step list already rewritten, and the next save would find those steps through it.
            foreach (var entry in _context.ChangeTracker.Entries().ToList())
            {
                if (entry.Entity is AssistantTurn or AssistantTurnStep)
                {
                    entry.State = EntityState.Detached;
                }
            }

            throw;
        }

        return result;
    }

    public Task<TurnUpsertResult> PlanUpsertAsync(
        string tenantId, Guid vendorId, IEnumerable<AssistantTurn> turns, CancellationToken cancellationToken = default) =>
        ResolveAsync(tenantId, vendorId, turns, apply: false, cancellationToken);

    public async Task<IReadOnlyList<AssistantTurn>> QueryAsync(TurnQuery query, CancellationToken cancellationToken = default)
    {
        var turns = _context.AssistantTurns
            .AsNoTracking()
            .Include(t => t.Steps)
            .Where(t => t.TenantId == query.TenantId && t.VendorId == query.VendorId);

        if (query.Since is { } since)
        {
            turns = turns.Where(t => t.OccurredAt >= since);
        }

        if (query.Until is { } until)
        {
            turns = turns.Where(t => t.OccurredAt < until);
        }

        if (!string.IsNullOrWhiteSpace(query.UserId))
        {
            turns = turns.Where(t => t.UserId == query.UserId);
        }

        if (!string.IsNullOrWhiteSpace(query.RunLabel))
        {
            turns = turns.Where(t => t.RunLabel == query.RunLabel);
        }

        var rows = await turns
            .OrderBy(t => t.OccurredAt)
            .ThenBy(t => t.TraceId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            row.Steps.Sort((a, b) => a.Ordinal.CompareTo(b.Ordinal));
        }

        return rows;
    }

    // Goes straight to the database and not through the change tracker, so a row already tracked in this context keeps its old label.
    public async Task<int> SetRunLabelAsync(
        string tenantId,
        Guid vendorId,
        DateTime since,
        DateTime until,
        string? userId,
        string label,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Length > MaxRunLabel)
        {
            throw new ArgumentException($"A run label must have something in it and be at most {MaxRunLabel} characters.", nameof(label));
        }

        var turns = _context.AssistantTurns
            .Where(t => t.TenantId == tenantId && t.VendorId == vendorId && t.OccurredAt >= since && t.OccurredAt < until);

        if (!string.IsNullOrWhiteSpace(userId))
        {
            turns = turns.Where(t => t.UserId == userId);
        }

        return await turns
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RunLabel, label), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> CountForPurgeAsync(
        string tenantId, Guid vendorId, DateTime? before, bool textOnly, CancellationToken cancellationToken = default)
    {
        var turns = _context.AssistantTurns.AsNoTracking().Where(t => t.TenantId == tenantId && t.VendorId == vendorId);

        if (before is { } cutoff)
        {
            turns = turns.Where(t => t.OccurredAt < cutoff);
        }

        if (textOnly)
        {
            turns = turns.Where(t => t.PromptText != null);
        }

        return await turns.CountAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> PurgeAsync(
        string tenantId, Guid vendorId, DateTime? before, bool textOnly, CancellationToken cancellationToken = default)
    {
        var turns = _context.AssistantTurns.Where(t => t.TenantId == tenantId && t.VendorId == vendorId);

        if (before is { } cutoff)
        {
            turns = turns.Where(t => t.OccurredAt < cutoff);
        }

        if (textOnly)
        {
            // The character count stays: it is not the text, and it still says how long the prompt was.
            return await turns
                .Where(t => t.PromptText != null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.PromptText, (string?)null), cancellationToken)
                .ConfigureAwait(false);
        }

        // The steps go with their turn through the foreign key's cascade.
        return await turns.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    // One routine for the real upsert and the dry-run plan, so a dry run cannot predict something the real run then does not do.
    private async Task<TurnUpsertResult> ResolveAsync(
        string tenantId,
        Guid vendorId,
        IEnumerable<AssistantTurn> turns,
        bool apply,
        CancellationToken cancellationToken)
    {
        var batch = turns.ToList();

        // Validate the whole batch before touching the shared context, so a rejected batch stages nothing. Messages name
        // no user and quote no text: both are personal data.
        var incoming = new Dictionary<string, AssistantTurn>(StringComparer.Ordinal);
        foreach (var turn in batch)
        {
            if (turn.TenantId != tenantId || turn.VendorId != vendorId)
            {
                throw new InvalidOperationException(
                    "A turn batch holds a turn for a different tenant or vendor than the one being stored.");
            }

            if (string.IsNullOrWhiteSpace(turn.TraceId))
            {
                throw new InvalidOperationException("A turn has no trace id.");
            }

            if (string.IsNullOrWhiteSpace(turn.UserId))
            {
                throw new InvalidOperationException("A turn has no user id.");
            }

            if (!string.Equals(turn.UserId, turn.UserId.ToLowerInvariant(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A turn's user id is not lowercase; the source must lowercase it so one person is one id.");
            }

            if (string.IsNullOrWhiteSpace(turn.AppId))
            {
                throw new InvalidOperationException("A turn has no app id.");
            }

            if (!turn.Traced && turn.Steps.Count > 0)
            {
                throw new InvalidOperationException("A turn that is not traced has steps.");
            }

            RequireLength(turn.TraceId, MaxTraceId, "trace id");
            RequireLength(turn.LogInsertId, MaxLogInsertId, "log entry id");
            RequireLength(turn.SessionId, MaxSessionId, "session id");
            RequireLength(turn.AppId, MaxAppId, "app id");
            RequireLength(turn.UserId, MaxUserId, "user id");
            RequireLength(turn.UserEmail, MaxEmail, "user email");
            RequireLength(turn.RequestedModel, MaxModel, "requested model");
            RequireLength(turn.AuditModel, MaxModel, "audit model");
            RequireLength(turn.AnswerState, MaxAnswerState, "answer state");
            RequireLength(turn.RunLabel, MaxRunLabel, "run label");
            foreach (var step in turn.Steps)
            {
                RequireLength(step.Name, MaxStepName, "step name");
            }

            if (turn.Steps.Select(s => s.Ordinal).Distinct().Count() != turn.Steps.Count || turn.Steps.Any(s => s.Ordinal < 0))
            {
                throw new InvalidOperationException("A turn has repeated or negative step positions.");
            }

            if (!incoming.TryAdd(turn.TraceId, turn))
            {
                throw new InvalidOperationException(
                    "A turn batch holds more than one turn for the same trace id; refusing to guess which is right.");
            }
        }

        var existing = new Dictionary<string, AssistantTurn>(StringComparer.Ordinal);
        foreach (var chunk in incoming.Keys.Chunk(ChunkSize))
        {
            var query = _context.AssistantTurns
                .Include(t => t.Steps)
                .Where(t => t.TenantId == tenantId && t.VendorId == vendorId && chunk.Contains(t.TraceId));
            var rows = await (apply ? query : query.AsNoTracking()).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                existing[row.TraceId] = row;
            }
        }

        var inserted = 0;
        var updated = 0;
        var unchanged = 0;

        foreach (var (traceId, turn) in incoming)
        {
            if (!existing.TryGetValue(traceId, out var current))
            {
                inserted++;
                if (apply)
                {
                    _context.AssistantTurns.Add(turn);
                }

                continue;
            }

            current.Steps.Sort((a, b) => a.Ordinal.CompareTo(b.Ordinal));
            var merged = TurnMerger.Merge(current, turn);
            if (TurnMerger.AreSame(current, merged))
            {
                unchanged++;
                continue;
            }

            updated++;
            if (!apply)
            {
                continue;
            }

            _context.Entry(current).CurrentValues.SetValues(merged);
            if (!TurnMerger.StepsAreSame(current.Steps, merged.Steps))
            {
                // Orphaned steps are deleted, because a step cannot exist without its turn.
                current.Steps.Clear();
                current.Steps.AddRange(merged.Steps);
            }
        }

        return new TurnUpsertResult(inserted, updated, unchanged);
    }

    // Names the field and the limit, never the value: a value can be a user or a prompt-derived string.
    private static void RequireLength(string? value, int max, string field)
    {
        if (value is not null && value.Length > max)
        {
            throw new InvalidOperationException($"A turn's {field} is longer than the {max} characters the table allows.");
        }
    }
}
