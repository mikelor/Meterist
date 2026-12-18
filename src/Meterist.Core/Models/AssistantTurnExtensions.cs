namespace Meterist.Core.Models;

/// <summary>Small readings of a turn that the list, the export and the report all show the same way.</summary>
public static class AssistantTurnExtensions
{
    /// <summary>
    /// The models that ran for the turn, in the order they started, joined by <c> &gt; </c> (for example <c>model-a &gt; model-b</c>).
    /// Empty when the turn has no trace: the chain is unknown, not empty.
    /// </summary>
    public static string ModelChain(this AssistantTurn turn) =>
        string.Join(" > ", turn.Steps.Where(s => s.Kind == TurnStepKind.GenerateContent).OrderBy(s => s.Ordinal).Select(s => s.Name));

    /// <summary>
    /// The cache-read input tokens summed over the turn's model calls, or null when no call reported any (not 0: unknown). Whether these
    /// are part of the turn's input tokens is not confirmed.
    /// </summary>
    public static long? CacheReadInputTokens(this AssistantTurn turn) => SumReported(turn, s => s.CacheReadInputTokens);

    /// <summary>The reasoning output tokens summed over the turn's model calls, or null when no call reported any. See <see cref="AssistantTurnStep.ReasoningOutputTokens"/>.</summary>
    public static long? ReasoningOutputTokens(this AssistantTurn turn) => SumReported(turn, s => s.ReasoningOutputTokens);

    private static long? SumReported(AssistantTurn turn, Func<AssistantTurnStep, long?> field)
    {
        long? total = null;
        foreach (var step in turn.Steps.Where(s => s.Kind == TurnStepKind.GenerateContent))
        {
            if (field(step) is { } value)
            {
                total = (total ?? 0) + value;
            }
        }

        return total;
    }

    /// <summary>Every step (model calls, tools, connectors, searches) as <c>Kind:name</c>, in order, joined by <c> | </c>.</summary>
    public static string StepList(this AssistantTurn turn) =>
        string.Join(" | ", turn.Steps.OrderBy(s => s.Ordinal).Select(s => $"{s.Kind}:{s.Name}"));
}
