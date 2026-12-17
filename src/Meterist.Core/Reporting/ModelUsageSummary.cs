using Meterist.Core.Models;

namespace Meterist.Core.Reporting;

/// <summary>Turns that one selection mode produced, grouped by the model the vendor's log recorded for them.</summary>
public sealed record ModelUsageByLoggedModel(TurnSelectionMode Mode, string Model, int Turns);

/// <summary>One model's calls across the traced turns: how many turns used it, how many calls, and their tokens.</summary>
public sealed record ModelUsageByRanModel(string Model, int Turns, long Calls, long InputTokens, long OutputTokens);

/// <summary>
/// Which models answered a window's assistant turns, as counts only: no prompt, no user, no id. Evaluation data, not billing: it has
/// no price. <see cref="UntracedTurns"/> had no trace, so their calls and tokens are unknown and appear in no figure below that needs them.
/// </summary>
public sealed class ModelUsageSummary
{
    public required string TenantId { get; init; }

    public required int TurnCount { get; init; }

    /// <summary>Turns with no trace: their calls and tokens are unknown, not zero.</summary>
    public required int UntracedTurns { get; init; }

    public required IReadOnlyDictionary<TurnSelectionMode, int> TurnsByMode { get; init; }

    /// <summary>Turns by mode and the model the log recorded, most turns first.</summary>
    public required IReadOnlyList<ModelUsageByLoggedModel> ByLoggedModel { get; init; }

    /// <summary>The models that actually ran, from the traces, most calls first.</summary>
    public required IReadOnlyList<ModelUsageByRanModel> ByRanModel { get; init; }

    /// <summary>
    /// Traced turns whose logged model is not one of the models that ran. On an Auto turn the log and the spans disagreed once in the
    /// owner's spike, so this says how often.
    /// </summary>
    public required int LoggedModelNotAmongRan { get; init; }

    /// <summary>Traced turns that called more than one distinct model.</summary>
    public required int TurnsWithSeveralModels { get; init; }
}

/// <summary>Builds a <see cref="ModelUsageSummary"/> from stored turns. Reads no prompt and keeps no user.</summary>
public static class ModelUsageSummarizer
{
    public const string NoModel = "(none recorded)";

    public static ModelUsageSummary Summarize(string tenantId, IEnumerable<AssistantTurn> turns)
    {
        var list = turns.ToList();

        var byMode = list
            .GroupBy(t => t.SelectionMode)
            .ToDictionary(g => g.Key, g => g.Count());

        var byLogged = list
            .GroupBy(t => (t.SelectionMode, Model: string.IsNullOrWhiteSpace(t.AuditModel) ? NoModel : t.AuditModel))
            .Select(g => new ModelUsageByLoggedModel(g.Key.SelectionMode, g.Key.Model, g.Count()))
            .OrderByDescending(r => r.Turns)
            .ThenBy(r => r.Mode)
            .ThenBy(r => r.Model, StringComparer.Ordinal)
            .ToList();

        var ran = new Dictionary<string, (int Turns, long Calls, long In, long Out)>(StringComparer.Ordinal);
        var notAmong = 0;
        var several = 0;
        foreach (var turn in list.Where(t => t.Traced))
        {
            var calls = turn.Steps.Where(s => s.Kind == TurnStepKind.GenerateContent).ToList();
            var distinct = calls.Select(s => s.Name).Distinct(StringComparer.Ordinal).ToList();
            if (distinct.Count > 1)
            {
                several++;
            }

            if (!string.IsNullOrWhiteSpace(turn.AuditModel) && distinct.Count > 0 && !distinct.Contains(turn.AuditModel, StringComparer.Ordinal))
            {
                notAmong++;
            }

            foreach (var group in calls.GroupBy(s => s.Name, StringComparer.Ordinal))
            {
                ran.TryGetValue(group.Key, out var current);
                ran[group.Key] = (
                    current.Turns + 1,
                    current.Calls + group.Count(),
                    current.In + group.Sum(s => s.InputTokens ?? 0),
                    current.Out + group.Sum(s => s.OutputTokens ?? 0));
            }
        }

        return new ModelUsageSummary
        {
            TenantId = tenantId,
            TurnCount = list.Count,
            UntracedTurns = list.Count(t => !t.Traced),
            TurnsByMode = byMode,
            ByLoggedModel = byLogged,
            ByRanModel = ran
                .Select(kv => new ModelUsageByRanModel(kv.Key, kv.Value.Turns, kv.Value.Calls, kv.Value.In, kv.Value.Out))
                .OrderByDescending(r => r.Calls)
                .ThenBy(r => r.Model, StringComparer.Ordinal)
                .ToList(),
            LoggedModelNotAmongRan = notAmong,
            TurnsWithSeveralModels = several,
        };
    }
}
