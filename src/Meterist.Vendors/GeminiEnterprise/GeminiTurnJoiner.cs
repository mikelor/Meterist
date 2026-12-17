using Meterist.Core.Models;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// What joining audit-log entries to trace steps produced, with counts of what could not be used. Holds no prompt and no user, only
/// the turns and counts, so a summary can be shown or logged. The turns themselves hold a user identity and, when capture is on,
/// prompt text: never log them.
/// </summary>
public sealed class TurnJoinResult
{
    /// <summary>The turns, oldest first, ready for <c>ITurnRepository.UpsertAsync</c>.</summary>
    public required IReadOnlyList<AssistantTurn> Turns { get; init; }

    /// <summary>Turns with an audit entry but no trace, so their calls, tokens and steps are unknown.</summary>
    public int UntracedTurns { get; init; }

    /// <summary>Traces with no audit entry in the window (another app's turns, or turns outside it). Not stored.</summary>
    public int UnmatchedTraces { get; init; }

    /// <summary>Audit entries that repeated a trace ID already seen; the more complete one was kept.</summary>
    public int DuplicateEntries { get; init; }

    /// <summary>Turns whose audit entry named no user; they are stored under the user id <see cref="GeminiTurnJoiner.UnknownUser"/>.</summary>
    public int TurnsWithoutUser { get; init; }

    /// <summary>With capture on, turns whose prompt was the placeholder, meaning content logging is off.</summary>
    public int ElidedPrompts { get; init; }
}

/// <summary>
/// Joins the Gemini Enterprise audit-log entries to the Cloud Trace steps by trace ID and produces the turns to store. Pure: no I/O,
/// no clock, so every case is unit-tested without a network or a database. The turn's facts come from the audit entry (who, when,
/// which mode, which model the log recorded, the prompt when capture is on); its steps, call count, token totals, start and
/// duration come from the trace. On an Auto turn the audit model can differ from the models in the steps: both are kept and neither
/// overwrites the other.
/// </summary>
public static class GeminiTurnJoiner
{
    /// <summary>The user id used when an audit entry names no user.</summary>
    public const string UnknownUser = "unknown";

    public static TurnJoinResult Join(
        string tenantId,
        Guid vendorId,
        IEnumerable<AuditTurnEntry> entries,
        IEnumerable<TurnTrace> traces,
        string? runLabel = null)
    {
        // Trace IDs are hex and the two sources have been seen to differ in case.
        var tracesById = new Dictionary<string, TurnTrace>(StringComparer.OrdinalIgnoreCase);
        foreach (var trace in traces)
        {
            if (!tracesById.TryGetValue(trace.TraceId, out var existing) || trace.Steps.Count > existing.Steps.Count)
            {
                tracesById[trace.TraceId] = trace;
            }
        }

        var chosen = new Dictionary<string, AuditTurnEntry>(StringComparer.OrdinalIgnoreCase);
        var duplicates = 0;
        foreach (var entry in entries)
        {
            if (!chosen.TryGetValue(entry.TraceId, out var existing))
            {
                chosen[entry.TraceId] = entry;
                continue;
            }

            duplicates++;
            if (Completeness(entry) > Completeness(existing))
            {
                chosen[entry.TraceId] = entry;
            }
        }

        var turns = new List<AssistantTurn>();
        var untraced = 0;
        var withoutUser = 0;
        var elided = 0;
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in chosen.Values.OrderBy(e => e.Timestamp).ThenBy(e => e.TraceId, StringComparer.Ordinal))
        {
            var (userId, email) = ParseUser(entry.UserPrincipal);
            if (userId == UnknownUser)
            {
                withoutUser++;
            }

            if (entry.ContentElided)
            {
                elided++;
            }

            var steps = new List<AssistantTurnStep>();
            long input = 0;
            long output = 0;
            var calls = 0;
            DateTime? startedAt = null;
            long? duration = null;
            var traced = tracesById.TryGetValue(entry.TraceId, out var trace);
            if (traced && trace is not null)
            {
                matched.Add(trace.TraceId);
                startedAt = trace.StartedAt;
                duration = trace.DurationMs;
                for (var i = 0; i < trace.Steps.Count; i++)
                {
                    var step = trace.Steps[i];
                    steps.Add(new AssistantTurnStep
                    {
                        Ordinal = i,
                        Kind = step.Kind,
                        Name = step.Name,
                        StartedAt = step.StartedAt,
                        DurationMs = step.DurationMs,
                        InputTokens = step.InputTokens,
                        OutputTokens = step.OutputTokens,
                    });

                    if (step.Kind == TurnStepKind.GenerateContent)
                    {
                        calls++;
                        input += step.InputTokens ?? 0;
                        output += step.OutputTokens ?? 0;
                    }
                }
            }
            else
            {
                untraced++;
            }

            turns.Add(new AssistantTurn
            {
                TenantId = tenantId,
                VendorId = vendorId,
                TraceId = entry.TraceId,
                LogInsertId = entry.InsertId,
                SessionId = entry.SessionId,
                AppId = entry.AppId,
                OccurredAt = entry.Timestamp,
                StartedAt = startedAt,
                DurationMs = duration,
                UserId = userId,
                UserEmail = email,
                SelectionMode = entry.SelectionMode,
                RequestedModel = entry.RequestedModel,
                AuditModel = entry.Model,
                AnswerState = entry.AnswerState,
                PromptText = entry.PromptText,
                PromptCharCount = entry.PromptText?.Length ?? 0,
                CallCount = calls,
                InputTokens = input,
                OutputTokens = output,
                Traced = traced,
                RunLabel = string.IsNullOrWhiteSpace(runLabel) ? null : runLabel.Trim(),
                Steps = steps,
            });
        }

        return new TurnJoinResult
        {
            Turns = turns,
            UntracedTurns = untraced,
            UnmatchedTraces = tracesById.Keys.Count(id => !matched.Contains(id)),
            DuplicateEntries = duplicates,
            TurnsWithoutUser = withoutUser,
            ElidedPrompts = elided,
        };
    }

    /// <summary>
    /// Turns a user principal into a stable, lowercased user id and, when there is one, an email. An email (with or without an
    /// IAM <c>user:</c> prefix) is its own id; a workforce principal
    /// (<c>principal://iam.googleapis.com/locations/global/workforcePools/&lt;pool&gt;/subject/&lt;subject&gt;</c>) is its subject; anything else
    /// is kept whole. A blank principal is <see cref="UnknownUser"/>. The email is set only when the id contains an <c>@</c>.
    /// </summary>
    public static (string UserId, string? Email) ParseUser(string? principal)
    {
        var value = principal?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return (UnknownUser, null);
        }

        const string subjectMarker = "/subject/";
        var marker = value.LastIndexOf(subjectMarker, StringComparison.OrdinalIgnoreCase);
        if (value.StartsWith("principal://", StringComparison.OrdinalIgnoreCase) && marker >= 0)
        {
            value = value[(marker + subjectMarker.Length)..];
        }
        else if (value.StartsWith("user:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["user:".Length..];
        }

        value = value.Trim().ToLowerInvariant();
        if (value.Length == 0)
        {
            return (UnknownUser, null);
        }

        return (value, value.Contains('@', StringComparison.Ordinal) ? value : null);
    }

    // When one trace appears twice, keep the entry that tells more: one with the prompt, then more of the model facts.
    private static int Completeness(AuditTurnEntry entry) =>
        (entry.PromptText is not null ? 8 : 0)
        + (entry.Model is not null ? 4 : 0)
        + (entry.UserPrincipal is not null ? 2 : 0)
        + (entry.AnswerState is not null ? 1 : 0);
}
