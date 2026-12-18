using Meterist.Core.Models;

namespace Meterist.Core.Reporting;

/// <summary>The headline figures of the evaluator report's dashboard.</summary>
public sealed record DashboardKpis(
    int Turns,
    int Users,
    int Conversations,
    int Traced,
    int AutoTurns,
    double? MedianTurnSeconds,
    double? P95TurnSeconds,
    double? AverageCallsPerTurn,
    long InputTokens,
    long OutputTokens,
    int ComparableAutoTurns,
    int AutoTurnsThatDiffered,
    double? MedianModelCallShare,
    int TurnsWithReplyLength,
    int RecordedBelowReply,
    int ThinTraces,
    int ThinTracesBelowReply);

/// <summary>
/// For Auto turns that succeeded, have a reply length, are not thin traces and whose recorded calls used one model: how often the recorded calls' output
/// tokens were at least the reply's estimated size, by the model the audit log named and the model in the recorded calls. A low share says the recorded
/// calls were too small to have written the answer.
/// </summary>
public sealed record ReplyCoverageRow(string AuditModel, string RecordedModel, int Turns, double CoveredShare, double MedianRatio)
{
    public bool SameModel => string.Equals(AuditModel, RecordedModel, StringComparison.Ordinal);
}

/// <summary>
/// One selection mode's grid of the model the log recorded (rows) against the model that ran (columns). The cell for a row and a column is
/// the number of turns; <see cref="Rows"/> and <see cref="Columns"/> are the labels, most turns first, with the extras folded into
/// <see cref="TurnDashboard.OtherLabel"/>.
/// </summary>
public sealed record RoutingGrid(
    TurnSelectionMode Mode,
    string RowTitle,
    IReadOnlyList<string> Rows,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<int>> Counts,
    int Turns);

/// <summary>One model's calls: how many turns used it, how many calls, how long a call took and how many tokens went in and out per call.</summary>
public sealed record ModelProfileRow(
    string Model,
    int Turns,
    int Calls,
    double? MedianCallSeconds,
    double? P95CallSeconds,
    double? AverageInputTokens,
    double? AverageOutputTokens);

/// <summary>The turns of one UTC day by the label of the model that ran.</summary>
public sealed record DayMixRow(DateOnly Day, IReadOnlyDictionary<string, int> Counts)
{
    public int Total => Counts.Values.Sum();
}

/// <summary>
/// What the evaluator report's dashboard shows, worked out from the stored turns: headline figures, how the log's model compares with the
/// model that ran, a profile of each model, and the model mix per day. Pure, with no prompt and no vendor call, and all of it counts
/// and durations: evaluation data, not billing.
/// </summary>
public sealed class TurnDashboard
{
    public const string NoTrace = "(no model-call data)";
    public const string NoModelCall = "(no model call)";
    public const string SeveralModels = "several models";
    public const string OtherLabel = "(other)";
    public const string NoneRecorded = "(none recorded)";

    /// <summary>How many models get their own colour, row or column; the rest are folded into <see cref="OtherLabel"/>.</summary>
    public const int MaxNamed = 8;

    public required DashboardKpis Kpis { get; init; }

    public required IReadOnlyList<RoutingGrid> Grids { get; init; }

    public required IReadOnlyList<ModelProfileRow> Profile { get; init; }

    /// <summary>The days that have turns, oldest first.</summary>
    public required IReadOnlyList<DayMixRow> DayMix { get; init; }

    /// <summary>The labels of the day mix in stacking order: models by turns, then the special labels that appear.</summary>
    public required IReadOnlyList<string> MixLabels { get; init; }

    /// <summary>The models that have their own colour (the top <see cref="MaxNamed"/> by turns, most first); the position is the colour slot.</summary>
    public required IReadOnlyList<string> NamedModels { get; init; }

    /// <summary>The reply-length comparison by audit-log model and recorded model, most turns first; empty when no turn has a reply length.</summary>
    public required IReadOnlyList<ReplyCoverageRow> ReplyCoverage { get; init; }

    /// <summary>How many turns the reply-length table would have counted had they not been thin traces; they are left out of it.</summary>
    public required int ThinTraceTurnsLeftOut { get; init; }

    /// <summary>The model that ran for a turn: its one model, <see cref="SeveralModels"/>, <see cref="NoModelCall"/> or <see cref="NoTrace"/>.</summary>
    public static string RanLabel(AssistantTurn turn)
    {
        if (!turn.Traced)
        {
            return NoTrace;
        }

        var distinct = turn.Steps
            .Where(s => s.Kind == TurnStepKind.GenerateContent)
            .Select(s => s.Name)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return distinct.Count switch { 0 => NoModelCall, 1 => distinct[0], _ => SeveralModels };
    }

    /// <summary>
    /// True when the vendor logged the turn's answer as succeeded. A turn that did not succeed (a failed one carries no answer state at all) has no answer to
    /// compare with, so the reply-length indicator leaves it out.
    /// </summary>
    public static bool Succeeded(AssistantTurn turn) => string.Equals(turn.AnswerState, "SUCCEEDED", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the turn's trace holds exactly one recorded step and it is a model call: no second call, connector, tool or search. Such a trace may be
    /// incomplete, so the call that wrote the answer may not be among the recorded ones. In live checks these were rare outside one burst of automated
    /// traffic, and there the recorded output was far more often below the reply's size than on turns with two or more steps. It is a hint about the
    /// trace, not proof that anything is missing: a one-call turn can be complete.
    /// </summary>
    public static bool IsThinTrace(AssistantTurn turn) =>
        turn.Traced && turn.Steps.Count == 1 && turn.Steps[0].Kind == TurnStepKind.GenerateContent;

    /// <summary>
    /// Whether the recorded calls' output tokens are at least the reply's estimated size: true when they are, false when they are smaller (so the recorded
    /// calls probably did not write the answer), and null when it cannot be told (the answer did not succeed, no trace or model call, or no reply length). A
    /// rough comparison: the reply's tokens are estimated from its length (see <see cref="AssistantTurnExtensions.CharsPerToken"/>), and thinking and
    /// tool-call output also count in the recorded tokens.
    /// </summary>
    public static bool? RecordedOutputCoversReply(AssistantTurn turn)
    {
        if (!Succeeded(turn) || !turn.Traced || turn.ReplyCharCount is not > 0 || !turn.Steps.Any(s => s.Kind == TurnStepKind.GenerateContent))
        {
            return null;
        }

        return turn.OutputTokens >= turn.ReplyTokenEstimate();
    }

    /// <summary>
    /// The share of the turn's length (0 to 1) that lies inside its recorded model calls, or null when it has no trace or no length. A turn whose
    /// recorded calls cover only a small share spent most of its time outside any model call the trace recorded, so the models in those calls
    /// may not include whatever wrote the answer. Calls that overlap are counted once each, so the share is capped at 1.
    /// </summary>
    public static double? ModelCallShare(AssistantTurn turn)
    {
        if (!turn.Traced || turn.DurationMs is not { } total || total <= 0)
        {
            return null;
        }

        var inCalls = turn.Steps
            .Where(s => s.Kind == TurnStepKind.GenerateContent && s.DurationMs is >= 0)
            .Sum(s => s.DurationMs!.Value);
        return Math.Min(1.0, (double)inCalls / total);
    }

    /// <summary>
    /// True when the turn ran exactly one model, the log named a model, and they are not the same one. A turn that ran several models or none, or
    /// whose log named none, is not comparable and is never counted as differing.
    /// </summary>
    public static bool Differs(AssistantTurn turn)
    {
        var ran = RanLabel(turn);
        return ran is not (NoTrace or NoModelCall or SeveralModels)
            && !string.IsNullOrWhiteSpace(turn.AuditModel)
            && !string.Equals(ran, turn.AuditModel, StringComparison.Ordinal);
    }

    public static TurnDashboard Build(IReadOnlyList<AssistantTurn> turns)
    {
        var ranLabels = turns.Select(RanLabel).ToList();

        // The real model names, most turns first, are what get a colour; this one order is used by every chart and table so a model keeps its colour.
        var named = ranLabels
            .Where(l => l is not (NoTrace or NoModelCall or SeveralModels))
            .GroupBy(l => l, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key)
            .ToList();
        var top = named.Take(MaxNamed).ToHashSet(StringComparer.Ordinal);
        string Fold(string label) => top.Contains(label) || label is NoTrace or NoModelCall or SeveralModels ? label : OtherLabel;

        var traced = turns.Where(t => t.Traced).ToList();
        var durations = turns.Where(t => t.DurationMs is not null).Select(t => t.DurationMs!.Value / 1000.0).ToList();
        var auto = turns.Where(t => t.SelectionMode == TurnSelectionMode.Auto).ToList();
        var comparable = auto.Where(t => RanLabel(t) is not (NoTrace or NoModelCall or SeveralModels) && !string.IsNullOrWhiteSpace(t.AuditModel)).ToList();

        var kpis = new DashboardKpis(
            Turns: turns.Count,
            Users: turns.Select(t => string.IsNullOrWhiteSpace(t.UserId) ? "(unknown)" : t.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            Conversations: turns.Where(t => !string.IsNullOrEmpty(t.ConversationId)).Select(t => t.ConversationId!).Distinct(StringComparer.Ordinal).Count(),
            Traced: traced.Count,
            AutoTurns: auto.Count,
            MedianTurnSeconds: Percentile(durations, 0.5),
            P95TurnSeconds: Percentile(durations, 0.95),
            AverageCallsPerTurn: traced.Count == 0 ? null : traced.Average(t => (double)t.CallCount),
            InputTokens: traced.Sum(t => t.InputTokens),
            OutputTokens: traced.Sum(t => t.OutputTokens),
            ComparableAutoTurns: comparable.Count,
            AutoTurnsThatDiffered: comparable.Count(Differs),
            MedianModelCallShare: Percentile(turns.Select(ModelCallShare).Where(s => s is not null).Select(s => s!.Value).ToList(), 0.5),
            TurnsWithReplyLength: turns.Count(t => RecordedOutputCoversReply(t) is not null),
            RecordedBelowReply: turns.Count(t => RecordedOutputCoversReply(t) == false),
            ThinTraces: turns.Count(IsThinTrace),
            ThinTracesBelowReply: turns.Count(t => IsThinTrace(t) && RecordedOutputCoversReply(t) == false));

        var grids = new List<RoutingGrid>();
        foreach (var mode in new[] { TurnSelectionMode.Auto, TurnSelectionMode.Explicit })
        {
            var inMode = turns.Where(t => t.SelectionMode == mode).ToList();
            if (inMode.Count == 0)
            {
                continue;
            }

            // On an Explicit turn the interesting row is the model that was asked for; the log's own model is the fallback.
            string RowLabel(AssistantTurn t) => mode == TurnSelectionMode.Explicit && !string.IsNullOrWhiteSpace(t.RequestedModel)
                ? t.RequestedModel!
                : string.IsNullOrWhiteSpace(t.AuditModel) ? NoneRecorded : t.AuditModel!;

            var rowNames = inMode.GroupBy(RowLabel, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).ToList();
            var topRows = rowNames.Take(MaxNamed).ToHashSet(StringComparer.Ordinal);
            string FoldRow(string label) => topRows.Contains(label) ? label : OtherLabel;

            var cells = inMode.GroupBy(t => (Row: FoldRow(RowLabel(t)), Col: Fold(RanLabel(t)))).ToDictionary(g => g.Key, g => g.Count());
            var rows = rowNames.Take(MaxNamed).Concat(rowNames.Count > MaxNamed ? [OtherLabel] : []).ToList();
            var columns = Order(cells.Keys.Select(k => k.Col).Distinct(StringComparer.Ordinal), named);

            grids.Add(new RoutingGrid(
                mode,
                mode == TurnSelectionMode.Auto ? "Audit-log model" : "Model asked for",
                rows,
                columns,
                rows.Select(r => (IReadOnlyList<int>)columns.Select(c => cells.GetValueOrDefault((r, c))).ToList()).ToList(),
                inMode.Count));
        }

        var profile = traced
            .SelectMany(t => t.Steps.Where(s => s.Kind == TurnStepKind.GenerateContent).Select(s => (Turn: t, Step: s)))
            .GroupBy(x => x.Step.Name, StringComparer.Ordinal)
            .Select(g =>
            {
                var seconds = g.Where(x => x.Step.DurationMs is not null).Select(x => x.Step.DurationMs!.Value / 1000.0).ToList();
                var inputs = g.Where(x => x.Step.InputTokens is not null).Select(x => (double)x.Step.InputTokens!.Value).ToList();
                var outputs = g.Where(x => x.Step.OutputTokens is not null).Select(x => (double)x.Step.OutputTokens!.Value).ToList();
                return new ModelProfileRow(
                    g.Key,
                    g.Select(x => x.Turn.TraceId).Distinct(StringComparer.Ordinal).Count(),
                    g.Count(),
                    Percentile(seconds, 0.5),
                    Percentile(seconds, 0.95),
                    inputs.Count == 0 ? null : inputs.Average(),
                    outputs.Count == 0 ? null : outputs.Average());
            })
            .OrderByDescending(r => r.Calls)
            .ThenBy(r => r.Model, StringComparer.Ordinal)
            .ToList();

        var mix = turns
            .GroupBy(t => DateOnly.FromDateTime(t.OccurredAt))
            .OrderBy(g => g.Key)
            .Select(g => new DayMixRow(g.Key, g.GroupBy(t => Fold(RanLabel(t))).ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal)))
            .ToList();
        var mixLabels = Order(mix.SelectMany(d => d.Counts.Keys).Distinct(StringComparer.Ordinal), named);

        // A thin trace is not counted in the table: its recorded calls may not include the one that wrote the answer, which is what the table asks.
        bool InCoverage(AssistantTurn t) =>
            RecordedOutputCoversReply(t) is not null && RanLabel(t) is not (NoTrace or NoModelCall or SeveralModels) && !string.IsNullOrWhiteSpace(t.AuditModel);
        var coverage = auto
            .Where(t => InCoverage(t) && !IsThinTrace(t))
            .GroupBy(t => (Audit: t.AuditModel!, Recorded: RanLabel(t)))
            .Select(g => new ReplyCoverageRow(
                g.Key.Audit,
                g.Key.Recorded,
                g.Count(),
                (double)g.Count(t => RecordedOutputCoversReply(t) == true) / g.Count(),
                Percentile(g.Select(t => t.OutputTokens / Math.Max(t.ReplyTokenEstimate()!.Value, 1.0)).ToList(), 0.5) ?? 0))
            .OrderByDescending(r => r.Turns)
            .ThenBy(r => r.AuditModel, StringComparer.Ordinal)
            .ThenBy(r => r.RecordedModel, StringComparer.Ordinal)
            .Take(12)
            .ToList();

        return new TurnDashboard
        {
            Kpis = kpis, Grids = grids, Profile = profile, DayMix = mix, MixLabels = mixLabels, NamedModels = named.Take(MaxNamed).ToList(), ReplyCoverage = coverage,
            ThinTraceTurnsLeftOut = auto.Count(t => InCoverage(t) && IsThinTrace(t)),
        };
    }

    // Named models in their fixed order, then the special labels in a fixed order, so every chart stacks the same way.
    private static List<string> Order(IEnumerable<string> labels, IReadOnlyList<string> namedOrder)
    {
        var present = labels.ToHashSet(StringComparer.Ordinal);
        var result = namedOrder.Where(present.Contains).ToList();
        foreach (var special in new[] { SeveralModels, OtherLabel, NoModelCall, NoTrace })
        {
            if (present.Contains(special))
            {
                result.Add(special);
            }
        }

        return result;
    }

    /// <summary>The nearest-rank percentile of the values, or null when there are none.</summary>
    public static double? Percentile(IReadOnlyList<double> values, double fraction)
    {
        if (values.Count == 0)
        {
            return null;
        }

        var sorted = values.OrderBy(v => v).ToList();
        var index = (int)Math.Ceiling(fraction * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }
}
