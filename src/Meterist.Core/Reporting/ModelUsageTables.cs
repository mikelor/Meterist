using System.Globalization;
using System.Net;
using System.Text;
using Meterist.Core.Models;

namespace Meterist.Core.Reporting;

/// <summary>The HTML tables for a <see cref="ModelUsageSummary"/>, shared by the opt-in section of the standard report and the evaluator report. Text-free: counts and model names.</summary>
internal static class ModelUsageTables
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static void Append(StringBuilder html, ModelUsageSummary summary)
    {
        if (summary.TurnCount == 0)
        {
            html.Append("    <p class=\"small-note\">No turns are stored for this period.</p>\n");
            return;
        }

        html.Append("    <h4 class=\"vendor-subhead\">How the model was chosen</h4>\n");
        html.Append("    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>Selection</th><th class=\"figure\">Turns</th><th class=\"figure\">Share</th></tr>\n        </thead>\n        <tbody>\n");
        foreach (var mode in new[] { TurnSelectionMode.Auto, TurnSelectionMode.Explicit, TurnSelectionMode.Unknown })
        {
            if (summary.TurnsByMode.TryGetValue(mode, out var count))
            {
                html.Append($"          <tr><th scope=\"row\">{Encode(Label(mode))}</th><td class=\"figure tabular\">{count.ToString("N0", Culture)}</td><td class=\"figure tabular\">{Percent(count, summary.TurnCount)}</td></tr>\n");
            }
        }

        html.Append($"          <tr><th scope=\"row\">All turns</th><td class=\"figure tabular\"><b>{summary.TurnCount.ToString("N0", Culture)}</b></td><td class=\"figure tabular\"></td></tr>\n");
        html.Append("        </tbody>\n      </table>\n    </div>\n");

        html.Append("    <h4 class=\"vendor-subhead\">Model the log recorded for each turn</h4>\n");
        html.Append("    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>Selection</th><th>Model</th><th class=\"figure\">Turns</th></tr>\n        </thead>\n        <tbody>\n");
        foreach (var row in summary.ByLoggedModel)
        {
            html.Append($"          <tr><td>{Encode(Label(row.Mode))}</td><td>{Encode(row.Model)}</td><td class=\"figure tabular\">{row.Turns.ToString("N0", Culture)}</td></tr>\n");
        }

        html.Append("        </tbody>\n      </table>\n    </div>\n");

        if (summary.ByRanModel.Count > 0)
        {
            html.Append("    <h4 class=\"vendor-subhead\">Models that actually ran (from the traces)</h4>\n");
            html.Append("    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>Model</th><th class=\"figure\">Turns</th><th class=\"figure\">Calls</th><th class=\"figure\">Input tokens</th><th class=\"figure\">Output tokens</th></tr>\n        </thead>\n        <tbody>\n");
            foreach (var row in summary.ByRanModel)
            {
                html.Append($"          <tr><td>{Encode(row.Model)}</td><td class=\"figure tabular\">{row.Turns.ToString("N0", Culture)}</td><td class=\"figure tabular\">{row.Calls.ToString("N0", Culture)}</td><td class=\"figure tabular\">{row.InputTokens.ToString("N0", Culture)}</td><td class=\"figure tabular\">{row.OutputTokens.ToString("N0", Culture)}</td></tr>\n");
            }

            html.Append("        </tbody>\n      </table>\n    </div>\n");
        }

        var traced = summary.TurnCount - summary.UntracedTurns;
        html.Append($"    <p class=\"small-note\">{traced.ToString("N0", Culture)} of {summary.TurnCount.ToString("N0", Culture)} turn(s) had a trace; the other {summary.UntracedTurns.ToString("N0", Culture)} have unknown calls and tokens, which are not counted above. ");
        if (traced > 0)
        {
            html.Append($"{summary.TurnsWithSeveralModels.ToString("N0", Culture)} traced turn(s) called more than one model, and in {summary.LoggedModelNotAmongRan.ToString("N0", Culture)} the model the log recorded was not one that ran. ");
        }

        html.Append("Tokens are the input and output counts on the model-call spans; cache-read and reasoning tokens, where a span reports them, are not part of these figures. This is evaluation data, not billing: it carries no price.</p>\n");
    }

    private static string Label(TurnSelectionMode mode) => mode switch
    {
        TurnSelectionMode.Auto => "Auto (the engine chose)",
        TurnSelectionMode.Explicit => "Explicit (the person chose)",
        _ => "Unknown",
    };

    private static string Percent(int part, int whole) =>
        whole == 0 ? "-" : (part * 100.0 / whole).ToString("0.0", Culture) + "%";

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
