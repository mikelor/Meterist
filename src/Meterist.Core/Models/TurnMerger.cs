namespace Meterist.Core.Models;

/// <summary>
/// The rule for storing a turn that is already stored: a re-read may add to a stored turn but must never make it worse.
/// The vendor's logs and traces age out unevenly, so a later pull of the same turn can come back thinner (no trace, fewer
/// spans, a placeholder where the prompt was); keeping the better of the two is what lets stored turns outlive the vendor's
/// retention. Pure, with no I/O, so every case is unit-tested without a database.
/// </summary>
public static class TurnMerger
{
    /// <summary>
    /// Returns the turn to store given what is stored (<paramref name="existing"/>) and what was just read
    /// (<paramref name="incoming"/>), which must be the same turn (same tenant, vendor and trace ID).
    /// <list type="bullet">
    /// <item>The trace data (start, duration, call count, tokens, steps, <see cref="AssistantTurn.Traced"/>) comes from the
    /// incoming read only when it is traced and has at least as many steps as the stored turn; otherwise the stored trace data stays.
    /// An untraced read never erases a trace; a stored untraced turn is filled in by a later traced read.</item>
    /// <item>The prompt text is replaced only by text with something in it; null, empty or blank (for example a placeholder that was turned into
    /// null) never erases a stored prompt.</item>
    /// <item>The time the turn was logged and the user are never replaced.</item>
    /// <item>A known selection mode, model, answer state, user email, session ID, log entry ID or run label is never replaced by
    /// an unknown or empty one.</item>
    /// </list>
    /// </summary>
    public static AssistantTurn Merge(AssistantTurn existing, AssistantTurn incoming)
    {
        if (existing.TenantId != incoming.TenantId || existing.VendorId != incoming.VendorId
            || !string.Equals(existing.TraceId, incoming.TraceId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Only two reads of the same turn can be merged.");
        }

        var useIncomingTrace = incoming.Traced && (!existing.Traced || incoming.Steps.Count >= existing.Steps.Count);
        var trace = useIncomingTrace ? incoming : existing;

        var incomingHasPrompt = !string.IsNullOrWhiteSpace(incoming.PromptText);

        return new AssistantTurn
        {
            TenantId = existing.TenantId,
            VendorId = existing.VendorId,
            TraceId = existing.TraceId,
            LogInsertId = Prefer(incoming.LogInsertId, existing.LogInsertId),
            SessionId = Prefer(incoming.SessionId, existing.SessionId),
            ConversationId = Prefer(incoming.ConversationId, existing.ConversationId),
            AppId = string.IsNullOrWhiteSpace(incoming.AppId) ? existing.AppId : incoming.AppId,
            // The time the vendor logged the turn and the person who sent it do not change between reads of the same turn, so the
            // stored values stay: a vendor that reports the time slightly differently would otherwise make every pull an update.
            OccurredAt = existing.OccurredAt,
            UserId = existing.UserId,
            UserEmail = Prefer(incoming.UserEmail, existing.UserEmail),
            SelectionMode = incoming.SelectionMode != TurnSelectionMode.Unknown ? incoming.SelectionMode : existing.SelectionMode,
            RequestedModel = Prefer(incoming.RequestedModel, existing.RequestedModel),
            AuditModel = Prefer(incoming.AuditModel, existing.AuditModel),
            AnswerState = Prefer(incoming.AnswerState, existing.AnswerState),
            PromptText = incomingHasPrompt ? incoming.PromptText : existing.PromptText,
            PromptCharCount = incomingHasPrompt
                ? incoming.PromptCharCount
                : Math.Max(existing.PromptCharCount, incoming.PromptCharCount),
            RunLabel = Prefer(incoming.RunLabel, existing.RunLabel),
            ReplyCharCount = incoming.ReplyCharCount ?? existing.ReplyCharCount,
            StartedAt = trace.StartedAt,
            DurationMs = trace.DurationMs,
            CallCount = trace.CallCount,
            InputTokens = trace.InputTokens,
            OutputTokens = trace.OutputTokens,
            Traced = trace.Traced,
            Steps = [.. trace.Steps],
        };
    }

    /// <summary>True when the two turns hold the same values, including the same steps in the same order.</summary>
    public static bool AreSame(AssistantTurn a, AssistantTurn b) =>
        a.TenantId == b.TenantId
        && a.VendorId == b.VendorId
        && string.Equals(a.TraceId, b.TraceId, StringComparison.Ordinal)
        && a.LogInsertId == b.LogInsertId
        && a.SessionId == b.SessionId
        && a.ConversationId == b.ConversationId
        && a.AppId == b.AppId
        && a.OccurredAt == b.OccurredAt
        && a.StartedAt == b.StartedAt
        && a.DurationMs == b.DurationMs
        && a.UserId == b.UserId
        && a.UserEmail == b.UserEmail
        && a.SelectionMode == b.SelectionMode
        && a.RequestedModel == b.RequestedModel
        && a.AuditModel == b.AuditModel
        && a.AnswerState == b.AnswerState
        && string.Equals(a.PromptText, b.PromptText, StringComparison.Ordinal)
        && a.PromptCharCount == b.PromptCharCount
        && a.ReplyCharCount == b.ReplyCharCount
        && a.CallCount == b.CallCount
        && a.InputTokens == b.InputTokens
        && a.OutputTokens == b.OutputTokens
        && a.Traced == b.Traced
        && a.RunLabel == b.RunLabel
        && StepsAreSame(a.Steps, b.Steps);

    /// <summary>True when the two step lists hold the same steps in the same order.</summary>
    public static bool StepsAreSame(IReadOnlyList<AssistantTurnStep> a, IReadOnlyList<AssistantTurnStep> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.Ordinal != y.Ordinal || x.Kind != y.Kind || x.Name != y.Name || x.StartedAt != y.StartedAt
                || x.DurationMs != y.DurationMs || x.InputTokens != y.InputTokens || x.OutputTokens != y.OutputTokens
                || x.FinishReason != y.FinishReason)
            {
                return false;
            }
        }

        return true;
    }

    private static string? Prefer(string? incoming, string? existing) =>
        string.IsNullOrWhiteSpace(incoming) ? existing : incoming;
}
