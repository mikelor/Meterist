using Meterist.Core.Models;

namespace Meterist.Vendors.GeminiEnterprise;

/// <summary>
/// One step of an assistant turn as its Cloud Trace spans show it: a model call, a tool, a connector or a search. Holds names,
/// times and counts only; a span's other labels (which can carry content) are never copied. A class, not a record.
/// </summary>
public sealed class TraceStep
{
    public required TurnStepKind Kind { get; init; }

    /// <summary>The model for a model call; the span's own name for a tool, connector or search.</summary>
    public required string Name { get; init; }

    public DateTime? StartedAt { get; init; }

    public long? DurationMs { get; init; }

    /// <summary>For a model call: <c>gen_ai.usage.input_tokens</c>, or null when the span does not carry it.</summary>
    public long? InputTokens { get; init; }

    /// <summary>For a model call: <c>gen_ai.usage.output_tokens</c>, or null when the span does not carry it.</summary>
    public long? OutputTokens { get; init; }

    /// <summary>For a model call: <c>gen_ai.usage.cache_read.input_tokens</c>, or null when the span does not carry it (the spike saw it in the log, not on spans).</summary>
    public long? CacheReadInputTokens { get; init; }

    /// <summary>For a model call: <c>gen_ai.usage.reasoning.output_tokens</c>, or null when the span does not carry it (the spike saw it in the log, not on spans).</summary>
    public long? ReasoningOutputTokens { get; init; }
}

/// <summary>One trace, reduced to what turn capture needs. Its steps are in the order they started.</summary>
public sealed class TurnTrace
{
    public required string TraceId { get; init; }

    /// <summary>When the turn started: the root <c>AssistantService/StreamAssist</c> span's start, else the earliest span's.</summary>
    public DateTime? StartedAt { get; init; }

    /// <summary>The root span's length, when there is a root span.</summary>
    public long? DurationMs { get; init; }

    public required IReadOnlyList<TraceStep> Steps { get; init; }
}

/// <summary>What reading the traces for a window returned.</summary>
public sealed class TraceReadResult
{
    public required IReadOnlyList<TurnTrace> Traces { get; init; }

    /// <summary>Traces that belong to a different app in the same project, counted and left out.</summary>
    public int OtherAppTraces { get; init; }

    /// <summary>Traces that could not be used (no trace ID), counted and left out.</summary>
    public int SkippedTraces { get; init; }
}

/// <summary>Seam between turn capture and the Cloud Trace read of the model calls behind Gemini Enterprise turns.</summary>
public interface IGeminiTraceRepository
{
    /// <summary>
    /// Every trace in the window from <paramref name="since"/> to <paramref name="until"/> (UTC, at most 30 days apart) that has a
    /// <c>generate_content</c> span and belongs to the credential's app (or names no app), following the page token to the end,
    /// once per trace ID. Cloud Trace treats both ends as inclusive and matches traces that overlap the window, so a trace at an
    /// edge can appear in two consecutive windows: storing it twice is harmless because turns are upserted by trace ID. A trace
    /// that names no app is returned here; the join with the audit log (which is app-filtered) is what keeps only this app's
    /// turns. Returns the complete window or throws.
    /// </summary>
    Task<TraceReadResult> ListTurnTracesAsync(
        GeminiCredential credential, DateTime since, DateTime until, CancellationToken cancellationToken = default);
}
