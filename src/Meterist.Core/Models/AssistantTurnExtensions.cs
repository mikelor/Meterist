namespace Meterist.Core.Models;

/// <summary>Small readings of a turn that the list, the export and the report all show the same way.</summary>
public static class AssistantTurnExtensions
{
    /// <summary>How many characters of reply are taken to be one token when the reply's length is turned into a token estimate. A rough, common figure for English text.</summary>
    public const double CharsPerToken = 4.0;

    /// <summary>The reply's estimated length in tokens (its character count divided by <see cref="CharsPerToken"/>), or null when the reply's length is unknown.</summary>
    public static double? ReplyTokenEstimate(this AssistantTurn turn) =>
        turn.ReplyCharCount is { } chars ? chars / CharsPerToken : null;

    /// <summary>
    /// The models that ran for the turn, in the order they started, joined by <c> &gt; </c> (for example <c>model-a &gt; model-b</c>).
    /// Empty when the turn has no trace: the chain is unknown, not empty.
    /// </summary>
    public static string ModelChain(this AssistantTurn turn) =>
        string.Join(" > ", turn.Steps.Where(s => s.Kind == TurnStepKind.GenerateContent).OrderBy(s => s.Ordinal).Select(s => s.Name));

    /// <summary>
    /// How each model call ended, in call order, joined by <c>|</c> (for example <c>stop|stop|length</c>); a call that reported none shows as
    /// <c>-</c>. Empty when no call reported one.
    /// </summary>
    public static string FinishReasons(this AssistantTurn turn)
    {
        var calls = turn.Steps.Where(s => s.Kind == TurnStepKind.GenerateContent).OrderBy(s => s.Ordinal).ToList();
        return calls.All(s => string.IsNullOrEmpty(s.FinishReason))
            ? string.Empty
            : string.Join("|", calls.Select(s => string.IsNullOrEmpty(s.FinishReason) ? "-" : s.FinishReason));
    }

    /// <summary>Every step (model calls, tools, connectors, searches) as <c>Kind:name</c>, in order, joined by <c> | </c>.</summary>
    public static string StepList(this AssistantTurn turn) =>
        string.Join(" | ", turn.Steps.OrderBy(s => s.Ordinal).Select(s => $"{s.Kind}:{s.Name}"));
}
