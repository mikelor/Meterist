using System.Text.RegularExpressions;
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

    /// <summary>Audit entries that repeated a trace ID already seen; their fields were combined into one turn.</summary>
    public int DuplicateEntries { get; init; }

    /// <summary>Turns whose audit entry named no user; they are stored under the user id <see cref="GeminiTurnJoiner.UnknownUser"/>.</summary>
    public int TurnsWithoutUser { get; init; }

    /// <summary>With capture on, turns whose prompt was the placeholder, meaning content logging is off.</summary>
    public int ElidedPrompts { get; init; }

    /// <summary>Entries left out because a field the store needs (trace or app ID) was blank or too long to be one.</summary>
    public int InvalidEntries { get; init; }
}

/// <summary>
/// Joins the Gemini Enterprise audit-log entries to the Cloud Trace steps by trace ID and produces the turns to store. Pure: no I/O,
/// no clock, so every case is unit-tested without a network or a database. The turn's facts come from the audit entry (who, when,
/// which mode, which model the log recorded, the prompt when capture is on); its steps, call count, token totals, start and
/// duration come from the trace. On an Auto turn the audit model can differ from the models in the steps: both are kept and neither
/// overwrites the other.
/// <para>
/// Everything it returns satisfies the store's rules, so one odd value cannot fail a whole pull: the user id is lowercase, every text
/// field is cut to its column's length (or left out if it is blank), and an entry whose trace or app ID cannot be stored is counted
/// in <see cref="TurnJoinResult.InvalidEntries"/> and left out. It is a pure function of the <i>set</i> of entries and traces: the
/// same inputs in any order give the same turns, so a re-read is recognised as unchanged.
/// </para>
/// </summary>
public static partial class GeminiTurnJoiner
{
    /// <summary>The user id used when an audit entry names no user. Not a value an identity provider would issue.</summary>
    public const string UnknownUser = "(unknown)";

    // The column limits in MeteristDbContext; the repository refuses anything longer.
    private const int MaxTraceId = 128;
    private const int MaxLogInsertId = 128;
    private const int MaxSessionId = 256;

    private const int MaxConversationId = 128;

    private const int MaxFinishReason = 64;
    private const int MaxAppId = 256;
    private const int MaxUserId = 256;
    private const int MaxEmail = 320;
    private const int MaxModel = 128;
    private const int MaxAnswerState = 64;
    private const int MaxRunLabel = 128;
    private const int MaxStepName = 256;

    public static TurnJoinResult Join(
        string tenantId,
        Guid vendorId,
        IEnumerable<AuditTurnEntry> entries,
        IEnumerable<TurnTrace> traces,
        string? runLabel = null)
    {
        // Trace IDs are hex, and the key is compared exactly, so they are all lowercased here: the same turn is then the same key
        // however a source happened to case it.
        var tracesById = new Dictionary<string, TurnTrace>(StringComparer.Ordinal);
        foreach (var trace in traces)
        {
            var key = trace.TraceId.ToLowerInvariant();
            if (!tracesById.TryGetValue(key, out var existing) || CompareTraces(trace, existing) > 0)
            {
                tracesById[key] = trace;
            }
        }

        var groups = new Dictionary<string, List<AuditTurnEntry>>(StringComparer.Ordinal);
        var invalid = 0;
        foreach (var entry in entries)
        {
            var key = entry.TraceId?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(key) || key.Length > MaxTraceId || string.IsNullOrWhiteSpace(entry.AppId) || entry.AppId.Length > MaxAppId)
            {
                invalid++;
                continue;
            }

            if (!groups.TryGetValue(key, out var list))
            {
                groups[key] = list = [];
            }

            list.Add(entry);
        }

        var turns = new List<AssistantTurn>();
        var untraced = 0;
        var withoutUser = 0;
        var elided = 0;
        var duplicates = 0;
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var label = Clamp(runLabel, MaxRunLabel);

        foreach (var (traceKey, list) in groups.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            duplicates += list.Count - 1;
            var entry = Combine(list);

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
            string? conversationId = null;
            var traced = tracesById.TryGetValue(traceKey, out var trace);
            if (traced && trace is not null)
            {
                matched.Add(traceKey);
                conversationId = GeminiIdentifiers.IsSafe(trace.ConversationId) ? Clamp(trace.ConversationId, MaxConversationId) : null;
                startedAt = trace.StartedAt;
                duration = trace.DurationMs is { } d && d >= 0 ? d : null;
                for (var i = 0; i < trace.Steps.Count; i++)
                {
                    var step = trace.Steps[i];
                    steps.Add(new AssistantTurnStep
                    {
                        Ordinal = i,
                        Kind = step.Kind,
                        Name = Clamp(step.Name, MaxStepName) ?? "unknown",
                        StartedAt = step.StartedAt,
                        DurationMs = step.DurationMs is { } sd && sd >= 0 ? sd : null,
                        InputTokens = NonNegative(step.InputTokens),
                        OutputTokens = NonNegative(step.OutputTokens),
                        FinishReason = Clamp(step.FinishReason, MaxFinishReason),
                    });

                    if (step.Kind == TurnStepKind.GenerateContent)
                    {
                        calls++;
                        input = AddSaturating(input, NonNegative(step.InputTokens) ?? 0);
                        output = AddSaturating(output, NonNegative(step.OutputTokens) ?? 0);
                    }
                }
            }
            else
            {
                untraced++;
            }

            var promptText = string.IsNullOrWhiteSpace(entry.PromptText) ? null : entry.PromptText;
            turns.Add(new AssistantTurn
            {
                TenantId = tenantId,
                VendorId = vendorId,
                TraceId = traceKey,
                LogInsertId = Clamp(entry.InsertId, MaxLogInsertId),
                SessionId = Clamp(entry.SessionId, MaxSessionId),
                ConversationId = conversationId,
                AppId = entry.AppId.Trim(),
                OccurredAt = entry.Timestamp,
                StartedAt = startedAt,
                DurationMs = duration,
                UserId = userId,
                UserEmail = email,
                SelectionMode = entry.SelectionMode,
                RequestedModel = Clamp(entry.RequestedModel, MaxModel),
                AuditModel = Clamp(entry.Model, MaxModel),
                AnswerState = Clamp(entry.AnswerState, MaxAnswerState),
                PromptText = promptText,
                PromptCharCount = promptText?.Length ?? 0,
                ReplyCharCount = entry.ReplyCharCount is { } replyChars and >= 0 ? replyChars : null,
                CallCount = calls,
                InputTokens = input,
                OutputTokens = output,
                Traced = traced,
                RunLabel = label,
                Steps = steps,
            });
        }

        // Ordered by the time the vendor logged the turn, then the trace ID, whatever order the entries arrived in.
        turns.Sort((a, b) =>
        {
            var byTime = a.OccurredAt.CompareTo(b.OccurredAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(a.TraceId, b.TraceId);
        });

        return new TurnJoinResult
        {
            Turns = turns,
            UntracedTurns = untraced,
            UnmatchedTraces = tracesById.Keys.Count(id => !matched.Contains(id)),
            DuplicateEntries = duplicates,
            TurnsWithoutUser = withoutUser,
            ElidedPrompts = elided,
            InvalidEntries = invalid,
        };
    }

    /// <summary>
    /// Turns a user principal into a stable, lowercased user id (at most 256 characters) and, when there is one, an email. An IAM
    /// <c>user:</c> prefix is dropped; an email is its own id; a workforce principal
    /// (<c>principal://iam.googleapis.com/locations/global/workforcePools/&lt;pool&gt;/subject/&lt;subject&gt;</c>) is its subject (everything after
    /// the first <c>/subject/</c>); anything else, a <c>serviceAccount:</c> principal included, is kept whole. A blank principal is
    /// <see cref="UnknownUser"/>. The email is set only when the id looks like one (a single <c>@</c>, no spaces, colons or slashes).
    /// </summary>
    public static (string UserId, string? Email) ParseUser(string? principal)
    {
        var value = principal?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return (UnknownUser, null);
        }

        if (value.StartsWith("user:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["user:".Length..].Trim();
        }

        const string subjectMarker = "/subject/";
        if (value.StartsWith("principal://", StringComparison.OrdinalIgnoreCase))
        {
            var marker = value.IndexOf(subjectMarker, StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
            {
                value = value[(marker + subjectMarker.Length)..];
            }
        }

        value = value.Trim().ToLowerInvariant();
        if (value.Length == 0)
        {
            return (UnknownUser, null);
        }

        if (value.Length > MaxUserId)
        {
            value = value[..MaxUserId];
        }

        var email = value.Length <= MaxEmail && SimpleEmail().IsMatch(value) ? value : null;
        return (value, email);
    }

    // Several entries for one trace are combined field by field, in an order that does not depend on how they arrived: the most
    // complete first, then the earliest, then by entry ID and by the fields themselves. The first usable value of each field wins,
    // and the turn is dated by the earliest entry.
    private static AuditTurnEntry Combine(List<AuditTurnEntry> list)
    {
        if (list.Count == 1)
        {
            return list[0];
        }

        var ordered = list
            .OrderByDescending(Completeness)
            .ThenBy(e => e.Timestamp)
            .ThenBy(e => e.InsertId, StringComparer.Ordinal)
            .ThenBy(e => e.Model, StringComparer.Ordinal)
            .ThenBy(e => e.UserPrincipal, StringComparer.Ordinal)
            .ThenBy(e => e.AnswerState, StringComparer.Ordinal)
            .ThenBy(e => e.SessionId, StringComparer.Ordinal)
            .ThenBy(e => e.RequestedModel, StringComparer.Ordinal)
            .ThenBy(e => e.PromptText, StringComparer.Ordinal)
            .ThenBy(e => e.ReplyCharCount)
            .ToList();

        static string? First(IEnumerable<AuditTurnEntry> entries, Func<AuditTurnEntry, string?> field) =>
            entries.Select(field).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        var prompt = First(ordered, e => e.PromptText);
        return new AuditTurnEntry
        {
            Timestamp = ordered.Min(e => e.Timestamp),
            InsertId = First(ordered, e => e.InsertId),
            TraceId = ordered[0].TraceId,
            AppId = ordered[0].AppId,
            UserPrincipal = First(ordered, e => e.UserPrincipal),
            SelectionMode = ordered.Select(e => e.SelectionMode).FirstOrDefault(m => m != TurnSelectionMode.Unknown),
            Model = First(ordered, e => e.Model),
            RequestedModel = First(ordered, e => e.RequestedModel),
            AnswerState = First(ordered, e => e.AnswerState),
            SessionId = First(ordered, e => e.SessionId),
            // The longest of the lengths the repeated entries report, so the choice does not depend on the order they arrived in.
            ReplyCharCount = ordered.Where(e => e.ReplyCharCount is not null).Select(e => e.ReplyCharCount).Max(),
            PromptText = prompt,
            ContentElided = prompt is null && ordered.Any(e => e.ContentElided),
        };
    }

    private static int Completeness(AuditTurnEntry entry) =>
        (!string.IsNullOrWhiteSpace(entry.PromptText) ? 16 : 0)
        + (!string.IsNullOrWhiteSpace(entry.Model) ? 8 : 0)
        + (!string.IsNullOrWhiteSpace(entry.UserPrincipal) ? 4 : 0)
        + (!string.IsNullOrWhiteSpace(entry.AnswerState) ? 2 : 0)
        + (entry.SelectionMode != TurnSelectionMode.Unknown ? 1 : 0);

    // Which of two traces for one ID is better: more steps, then the earlier start, then the longer, then more tokens, then by the
    // step names (ordinal, so the answer never depends on the culture). Positive means the first is better.
    private static int CompareTraces(TurnTrace a, TurnTrace b)
    {
        var bySteps = a.Steps.Count.CompareTo(b.Steps.Count);
        if (bySteps != 0)
        {
            return bySteps;
        }

        var byStart = Nullable.Compare(b.StartedAt, a.StartedAt);   // earlier is better; a missing start is worst
        if (a.StartedAt is null != b.StartedAt is null)
        {
            byStart = a.StartedAt is null ? -1 : 1;
        }

        if (byStart != 0)
        {
            return byStart;
        }

        var byDuration = (a.DurationMs ?? -1).CompareTo(b.DurationMs ?? -1);
        if (byDuration != 0)
        {
            return byDuration;
        }

        var byTokens = Tokens(a).CompareTo(Tokens(b));
        return byTokens != 0 ? byTokens : string.CompareOrdinal(Names(a), Names(b));

        static long Tokens(TurnTrace t) => t.Steps.Sum(s => (s.InputTokens ?? 0) + (s.OutputTokens ?? 0));
        static string Names(TurnTrace t) => string.Join('|', t.Steps.Select(s => s.Name));
    }

    private static string? Clamp(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length <= max)
        {
            return trimmed;
        }

        // Do not cut a surrogate pair in half.
        return trimmed[..(char.IsHighSurrogate(trimmed[max - 1]) ? max - 1 : max)];
    }

    private static long? NonNegative(long? value) => value is { } v && v >= 0 ? v : null;

    private static long AddSaturating(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

    [GeneratedRegex(@"^[^@\s:/\\]+@[^@\s:/\\]+$")]
    private static partial Regex SimpleEmail();
}
