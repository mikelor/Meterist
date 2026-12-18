namespace Meterist.Core.Models;

/// <summary>How the model for a turn was chosen: the Auto model picker, or the person's explicit choice.</summary>
public enum TurnSelectionMode
{
    /// <summary>The vendor did not say, or said something this version does not recognise.</summary>
    Unknown = 0,

    Auto = 1,

    Explicit = 2,
}

/// <summary>What one step of a turn was.</summary>
public enum TurnStepKind
{
    /// <summary>A span this version does not classify. Reserved: nothing produces it yet, and the Trace client drops spans it does not know.</summary>
    Other = 0,

    /// <summary>One model call. <see cref="AssistantTurnStep.Name"/> is the model, and the token counts are set.</summary>
    GenerateContent = 1,

    ExecuteTool = 2,

    InvokeConnector = 3,

    Search = 4,
}

/// <summary>
/// One assistant turn: a prompt sent to a vendor's assistant and the model calls the vendor ran to answer it. Used to
/// evaluate how the assistant chose its model (including the Auto picker). This is evaluation data, not billing: it carries
/// no price. Natural key is (TenantId, VendorId, TraceId); the trace ID is the vendor's own identifier for the turn, so a
/// pull that reads the same turn twice is an upsert, and a stored turn outlives the vendor's log retention.
/// <para>
/// <see cref="PromptText"/> is set only when the tenant's prompt capture is on (test tenants only). It must never reach
/// console output, a log, an exception message, an extraction note, a raw-extraction blob, the client spend report, a
/// committed fixture or a document. The vendor's response text is never stored at all. Holds a user identity, which is
/// personal data. A class with the default <c>ToString</c>, not a record, so logging an instance by accident prints a type
/// name and not its fields.
/// </para>
/// </summary>
public sealed class AssistantTurn
{
    public required string TenantId { get; init; }

    public required Guid VendorId { get; init; }

    /// <summary>The vendor's trace ID for the turn. Part of the natural key, and the join to the vendor's raw logs.</summary>
    public required string TraceId { get; init; }

    /// <summary>The log entry's own ID, to find the raw entry again. Null when the source did not give one.</summary>
    public string? LogInsertId { get; init; }

    /// <summary>The vendor's session (conversation) ID when the source carries one; null otherwise.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// The vendor's conversation id (<c>gen_ai.conversation.id</c> on the model-call spans), the same for every turn of one conversation, so
    /// a multi-turn exchange can be grouped. Null when the turn has no trace or the spans carry none. Whether it equals <see cref="SessionId"/> is unverified.
    /// </summary>
    public string? ConversationId { get; init; }

    /// <summary>The vendor's app (engine) the turn ran in.</summary>
    public required string AppId { get; init; }

    /// <summary>When the vendor logged the turn, in UTC.</summary>
    public required DateTime OccurredAt { get; init; }

    /// <summary>When the turn started according to its trace, in UTC. Null when there is no trace.</summary>
    public DateTime? StartedAt { get; init; }

    public long? DurationMs { get; init; }

    /// <summary>The vendor's stable user id (a lowercased identity, not renameable like a display name).</summary>
    public required string UserId { get; init; }

    public string? UserEmail { get; init; }

    public TurnSelectionMode SelectionMode { get; init; }

    /// <summary>The model the person asked for, when they chose one.</summary>
    public string? RequestedModel { get; init; }

    /// <summary>The model the vendor's audit log recorded for the turn. It can differ from the models in the steps on an Auto turn.</summary>
    public string? AuditModel { get; init; }

    /// <summary>The vendor's own state for the answer (succeeded, failed, blocked and so on), as it gave it.</summary>
    public string? AnswerState { get; init; }

    /// <summary>The prompt, only when capture is on. Never log or print it.</summary>
    public string? PromptText { get; init; }

    /// <summary>The prompt's length in characters; 0 when the prompt was not read (capture is off) or the log held no text.</summary>
    public int PromptCharCount { get; init; }

    /// <summary>
    /// The length in characters of the reply the vendor logged for the turn, or null when unknown. <b>Only the length is stored, never the reply.</b> Divided by
    /// <see cref="AssistantTurnExtensions.CharsPerToken"/> it estimates how many tokens the answer had, to compare with the output tokens of the recorded model
    /// calls: a turn whose recorded output is well below that estimate probably had its answer written by a call the trace does not record.
    /// </summary>
    public int? ReplyCharCount { get; init; }

    /// <summary>Model calls in the turn.</summary>
    public int CallCount { get; init; }

    public long InputTokens { get; init; }

    public long OutputTokens { get; init; }

    /// <summary>
    /// True when a trace with at least one model-call (<c>generate_content</c>) span was found for the turn, which is the only place token counts live.
    /// False does not mean the vendor has no trace for the turn: a live check found turns whose trace exists but holds no model-call span (a few, at the start
    /// of one tenant's data), and the read only asks for traces that have one. When false, the call count, tokens and steps are unknown, not zero.
    /// </summary>
    public bool Traced { get; init; }

    /// <summary>A free-text label an evaluator sets for a run of prompts (for example one benchmark session).</summary>
    public string? RunLabel { get; init; }

    /// <summary>The turn's steps in the order they happened.</summary>
    public List<AssistantTurnStep> Steps { get; init; } = [];
}

/// <summary>One step of a turn: a model call, a tool, a connector or a search. Never holds content, only names and counts.</summary>
public sealed class AssistantTurnStep
{
    /// <summary>The step's position in the turn, from 0.</summary>
    public required int Ordinal { get; init; }

    public required TurnStepKind Kind { get; init; }

    /// <summary>The model for a model call; the vendor's span name for a tool, connector or search.</summary>
    public required string Name { get; init; }

    public DateTime? StartedAt { get; init; }

    public long? DurationMs { get; init; }

    /// <summary>Set for a model call; null for other steps.</summary>
    public long? InputTokens { get; init; }

    /// <summary>Set for a model call; null for other steps.</summary>
    public long? OutputTokens { get; init; }

    /// <summary>
    /// Why a model call stopped (<c>gen_ai.response.finish_reasons</c>, for example <c>stop</c>; several are joined with a comma). Null for other
    /// steps and when the span does not carry it. Only a short plain word is kept, never anything that could be content.
    /// </summary>
    public string? FinishReason { get; init; }
}
