using Meterist.Core.Models;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// One assistant turn as the Gemini Enterprise user-activity audit log records it, reduced to an allowlist of fields. There is
/// no property for the response text or for anything else the log carries: it is never read into this type, so it cannot be
/// logged, stored or shown from here. A class with the default <c>ToString</c>, not a record, so logging an instance by accident
/// prints a type name and not its fields (it holds a user identity and, when capture is on, a prompt).
/// </summary>
public sealed class AuditTurnEntry
{
    /// <summary>When the vendor logged the turn, in UTC.</summary>
    public required DateTime Timestamp { get; init; }

    /// <summary>The log entry's own ID, to find the raw entry again.</summary>
    public string? InsertId { get; init; }

    /// <summary>The trace ID of the turn, without any <c>projects/.../traces/</c> prefix. The join to the Trace spans.</summary>
    public required string TraceId { get; init; }

    /// <summary>The app (engine) ID the turn ran in.</summary>
    public required string AppId { get; init; }

    /// <summary>The user's principal exactly as the log gives it (an email, or a workforce principal), unparsed.</summary>
    public string? UserPrincipal { get; init; }

    public TurnSelectionMode SelectionMode { get; init; }

    /// <summary>The model the log recorded as having run. On an Auto turn it can differ from the models in the spans.</summary>
    public string? Model { get; init; }

    /// <summary>The model the person asked for, on an Explicit turn.</summary>
    public string? RequestedModel { get; init; }

    /// <summary>The vendor's state for the answer (succeeded, failed and so on), as it gave it.</summary>
    public string? AnswerState { get; init; }

    /// <summary>The session ID, when the entry carries one (read from the answer's resource name; unverified).</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// The length in characters of the reply text the entry carries (<c>serviceTextReply</c>), or null when it carries none. <b>Only the length is
    /// read.</b> The text is never kept, logged, printed or stored; the length stands for how long the answer was, to compare with the output
    /// tokens of the recorded model calls.
    /// </summary>
    public int? ReplyCharCount { get; init; }

    /// <summary>The prompt text. Set only when the credential's prompt capture is on and the log holds the text. Never log or print it.</summary>
    public string? PromptText { get; init; }

    /// <summary>
    /// True when capture is on and the log holds the placeholder (exactly <c>&lt;elided&gt;</c>) instead of the prompt, which means
    /// content logging is off for the app. Always false when capture is off, because the prompt is not looked at then. With
    /// capture on, a null <see cref="PromptText"/> that is not flagged means the entry carried no text at all.
    /// </summary>
    public bool ContentElided { get; init; }
}

/// <summary>What reading the audit log for a window returned.</summary>
public sealed class AuditLogReadResult
{
    public required IReadOnlyList<AuditTurnEntry> Entries { get; init; }

    /// <summary>Entries that could not be used (no trace ID or no readable time), counted and left out.</summary>
    public int SkippedEntries { get; init; }
}

/// <summary>Seam between turn capture and the Cloud Logging read of the Gemini Enterprise user-activity log.</summary>
public interface IGeminiAuditLogRepository
{
    /// <summary>
    /// Every assistant-turn entry for the credential's app logged in [<paramref name="since"/>, <paramref name="until"/>)
    /// (UTC, at most 30 days apart), oldest first, following the page token to the end. Returns the complete window or throws:
    /// a silently truncated window would look like turns that never happened.
    /// </summary>
    Task<AuditLogReadResult> ListTurnEntriesAsync(
        GeminiCredential credential, DateTime since, DateTime until, CancellationToken cancellationToken = default);
}
