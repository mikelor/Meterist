using System.Globalization;
using System.Net;
using System.Text;

namespace Meterist.Core.Reporting;

/// <summary>
/// The dashboard at the top of the evaluator report: headline tiles, the log's model against the model that ran, a profile of each model
/// and the model mix per day. Plain HTML and inline SVG with no script, and every label is HTML-encoded. It holds counts, durations and
/// model names only: no prompt and no user. Colours are the report's validated categorical palette in a fixed order, so a model keeps its
/// colour in every chart and table; the legend and the table view carry identity too, so colour is never the only channel.
/// </summary>
public static class TurnDashboardRenderer
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static string Render(TurnDashboard dashboard)
    {
        var html = new StringBuilder();
        html.Append("  <section class=\"dashboard\" id=\"dashboard\">\n    <div class=\"eyebrow\">Dashboard</div>\n    <h2>At a glance</h2>\n");
        html.Append("    <p class=\"audit-intro\">All of the turns in this report, whatever the filters below are set to. Counts, durations and token totals: evaluation data, not billing.</p>\n");
        html.Append("    <p class=\"audit-intro\"><b>Two records of the model.</b> The <b>audit-log model</b> is the model field of the vendor's audit log entry for the turn (the vendor describes it as the model the assistant ran). The <b>recorded calls</b> are the model-call spans Cloud Trace holds for the turn. They are separate records and can disagree. A turn can also spend most of its time outside any recorded call (the share is shown under Seconds), so its recorded calls may not include the call that wrote the answer. Where the two disagree, neither can be taken as the model that wrote the answer: on some turns the recorded calls produced far fewer tokens than the reply is long, so they probably did not write it, and on others they produced plenty. The table below shows how often, for each pair of models, on the turns in this report. A <b>thin trace</b> (one recorded step) may be incomplete and is left out of that table. It is an estimate, not proof.</p>\n");

        AppendTiles(html, dashboard.Kpis);
        foreach (var grid in dashboard.Grids)
        {
            AppendGrid(html, grid, dashboard.Kpis);
        }

        AppendReplyCoverage(html, dashboard);
        AppendProfile(html, dashboard);
        AppendDayMix(html, dashboard);
        html.Append("  </section>\n\n");
        return html.ToString();
    }

    private static void AppendTiles(StringBuilder html, DashboardKpis k)
    {
        html.Append("    <div class=\"kpi-grid\">\n");
        Tile(html, "Turns", Number(k.Turns), $"{Number(k.Users)} user(s)" + (k.Conversations > 0 ? $" · {Number(k.Conversations)} conversation(s)" : string.Empty));
        Tile(html, "Auto mode", Percent(k.AutoTurns, k.Turns), $"{Number(k.AutoTurns)} of {Number(k.Turns)} turns");
        Tile(
            html, "Auto turns whose recorded calls used a different model than the audit log",
            k.ComparableAutoTurns == 0 ? "-" : Percent(k.AutoTurnsThatDiffered, k.ComparableAutoTurns),
            k.ComparableAutoTurns == 0 ? "no comparable Auto turns" : $"{Number(k.AutoTurnsThatDiffered)} of {Number(k.ComparableAutoTurns)} whose calls used one model");
        Tile(html, "With model-call data", Percent(k.Traced, k.Turns), $"{Number(k.Turns - k.Traced)} without (calls and tokens unknown)");
        if (k.ThinTraces > 0)
        {
            Tile(
                html, "Thin traces", Percent(k.ThinTraces, k.Traced),
                $"{Number(k.ThinTraces)} of {Number(k.Traced)} turns with model-call data hold a single recorded step; the call that wrote the answer may be missing");
        }

        Tile(html, "Turn time (median)", Seconds(k.MedianTurnSeconds), k.P95TurnSeconds is { } p95 ? $"slowest 5% over {Seconds(p95)}" : "no durations");
        Tile(
            html, "Time inside recorded model calls (median)", k.MedianModelCallShare is { } share ? (share * 100).ToString("0", Culture) + "%" : "-",
            "of a turn's length; the rest has no recorded model call");
        if (k.TurnsWithReplyLength > 0)
        {
            Tile(
                html, "Turns whose recorded output is below the reply's size", Percent(k.RecordedBelowReply, k.TurnsWithReplyLength),
                $"{Number(k.RecordedBelowReply)} of {Number(k.TurnsWithReplyLength)} with a reply length (estimate)"
                + (k.ThinTracesBelowReply > 0 ? $"; {Number(k.ThinTracesBelowReply)} thin trace(s) among them" : string.Empty));
        }

        Tile(
            html, "Model calls per turn", k.AverageCallsPerTurn is { } calls ? calls.ToString("0.0", Culture) : "-",
            $"{Number(k.InputTokens)} tokens in · {Number(k.OutputTokens)} out");
        html.Append("    </div>\n");
    }

    private static void Tile(StringBuilder html, string label, string value, string sub) =>
        html.Append("      <div class=\"kpi-card\">\n")
            .Append($"        <div class=\"kpi-label\">{Encode(label)}</div>\n")
            .Append($"        <div class=\"kpi-value tabular\">{Encode(value)}</div>\n")
            .Append($"        <div class=\"kpi-sub\">{Encode(sub)}</div>\n")
            .Append("      </div>\n");

    private static void AppendGrid(StringBuilder html, RoutingGrid grid, DashboardKpis kpis)
    {
        var modeName = grid.Mode.ToString();
        html.Append($"    <h4 class=\"vendor-subhead\">{Encode(modeName)} turns: {Encode(grid.RowTitle.ToLowerInvariant())} (rows) against the model in recorded calls (columns)</h4>\n");
        html.Append("    <div class=\"table-scroll\">\n      <table class=\"routing\">\n        <thead>\n          <tr><th>");
        html.Append(Encode(grid.RowTitle)).Append("</th>");
        foreach (var column in grid.Columns)
        {
            html.Append($"<th class=\"figure\">{Encode(column)}</th>");
        }

        html.Append("<th class=\"figure\">Turns</th></tr>\n        </thead>\n        <tbody>\n");
        for (var r = 0; r < grid.Rows.Count; r++)
        {
            var total = grid.Counts[r].Sum();
            html.Append($"          <tr><th scope=\"row\">{Encode(grid.Rows[r])}</th>");
            for (var c = 0; c < grid.Columns.Count; c++)
            {
                var count = grid.Counts[r][c];
                if (count == 0)
                {
                    html.Append("<td class=\"figure muted-dash\">-</td>");
                    continue;
                }

                var kind = CellKind(grid.Rows[r], grid.Columns[c]);
                var share = total == 0 ? 0 : (double)count / total;
                html.Append($"<td class=\"figure tabular cell-{kind}\" style=\"--p:{share.ToString("0.###", Culture)}\" title=\"{Encode(KindText(kind))}: {Number(count)} of {Number(total)} turn(s) in this row\">{Number(count)}</td>");
            }

            html.Append($"<td class=\"figure tabular\">{Number(total)}</td></tr>\n");
        }

        html.Append("        </tbody>\n      </table>\n    </div>\n");

        if (grid.Mode == Models.TurnSelectionMode.Auto && kpis.ComparableAutoTurns > 0)
        {
            html.Append($"    <p class=\"small-note\">{Number(kpis.AutoTurnsThatDiffered)} of {Number(kpis.ComparableAutoTurns)} Auto turns whose recorded calls used one model had a different model in the audit log. ");
        }
        else
        {
            html.Append("    <p class=\"small-note\">");
        }

        html.Append("<span class=\"swatch swatch-match\"></span> same model · <span class=\"swatch swatch-differ\"></span> a different model · <span class=\"swatch swatch-mixed\"></span> several models, no model call or no model-call data. The shade is the share of that row.</p>\n");
    }

    private static string CellKind(string row, string column) =>
        column is TurnDashboard.NoTrace or TurnDashboard.NoModelCall or TurnDashboard.SeveralModels ? "mixed"
        : string.Equals(row, column, StringComparison.Ordinal) ? "match"
        : "differ";

    private static string KindText(string kind) => kind switch { "match" => "Same model", "differ" => "A different model", _ => "Not comparable" };

    private static void AppendReplyCoverage(StringBuilder html, TurnDashboard dashboard)
    {
        if (dashboard.ReplyCoverage.Count == 0)
        {
            return;
        }

        html.Append("    <h4 class=\"vendor-subhead\">Could the recorded calls have written the reply?</h4>\n    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>Audit-log model</th><th>Model in recorded calls</th><th>Same model?</th><th class=\"figure\">Turns</th><th class=\"figure\">Recorded output at least the reply's size</th><th class=\"figure\">Median recorded &divide; reply</th></tr>\n        </thead>\n        <tbody>\n");
        foreach (var row in dashboard.ReplyCoverage)
        {
            html.Append($"          <tr><th scope=\"row\">{Swatch(dashboard, row.AuditModel)}{Encode(row.AuditModel)}</th><td>{Swatch(dashboard, row.RecordedModel)}{Encode(row.RecordedModel)}</td>")
                .Append($"<td>{(row.SameModel ? "yes" : "no")}</td><td class=\"figure tabular\">{Number(row.Turns)}</td>")
                .Append($"<td class=\"figure tabular\">{(row.CoveredShare * 100).ToString("0", Culture)}%</td><td class=\"figure tabular\">{row.MedianRatio.ToString("0.00", Culture)}</td></tr>\n");
        }

        html.Append("        </tbody>\n      </table>\n    </div>\n");
        html.Append($"    <p class=\"small-note\">Auto turns with a reply length whose recorded calls used one model. The reply's size is its length in characters divided by 4, an estimate of its tokens; it is compared with the output tokens of the recorded calls, which also include any thinking and tool-call output. A low share means the recorded calls were too small to have written the answer. Turns whose answer did not succeed are not counted. Thin traces are left out{ThinLeftOut(dashboard)}. Only the reply's length is kept, never its text.</p>\n");
    }

    private static string ThinLeftOut(TurnDashboard dashboard) =>
        dashboard.ThinTraceTurnsLeftOut > 0 ? $" ({Number(dashboard.ThinTraceTurnsLeftOut)} turn(s) here)" : string.Empty;

    private static void AppendProfile(StringBuilder html, TurnDashboard dashboard)
    {
        if (dashboard.Profile.Count == 0)
        {
            return;
        }

        html.Append("    <h4 class=\"vendor-subhead\">Each model in recorded calls</h4>\n    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>Model</th><th class=\"figure\">Turns</th><th class=\"figure\">Calls</th><th class=\"figure\">Median call</th><th class=\"figure\">Slowest 5%</th><th class=\"figure\">Input / call</th><th class=\"figure\">Output / call</th></tr>\n        </thead>\n        <tbody>\n");
        foreach (var row in dashboard.Profile)
        {
            html.Append($"          <tr><th scope=\"row\">{Swatch(dashboard, row.Model)}{Encode(row.Model)}</th>")
                .Append($"<td class=\"figure tabular\">{Number(row.Turns)}</td><td class=\"figure tabular\">{Number(row.Calls)}</td>")
                .Append($"<td class=\"figure tabular\">{Seconds(row.MedianCallSeconds)}</td><td class=\"figure tabular\">{Seconds(row.P95CallSeconds)}</td>")
                .Append($"<td class=\"figure tabular\">{Average(row.AverageInputTokens)}</td><td class=\"figure tabular\">{Average(row.AverageOutputTokens)}</td></tr>\n");
        }

        html.Append("        </tbody>\n      </table>\n    </div>\n");
        html.Append("    <p class=\"small-note\">A call is one model request inside a turn; a turn can make several. Median and slowest 5% are call lengths; input and output are average tokens per call. Input tokens grow call by call because each call carries the conversation and the tool results so far. Only turns with model-call data are counted.</p>\n");
    }

    private static void AppendDayMix(StringBuilder html, TurnDashboard dashboard)
    {
        if (dashboard.DayMix.Count == 0)
        {
            return;
        }

        const int width = 760, height = 220, left = 46, right = 8, top = 10, bottom = 26;
        var plotWidth = width - left - right;
        var plotHeight = height - top - bottom;
        var baseline = top + plotHeight;
        var max = NiceMax(dashboard.DayMix.Max(d => d.Total));
        var slot = (double)plotWidth / dashboard.DayMix.Count;
        var thickness = Math.Max(2, Math.Min(24, slot - 4));

        html.Append("    <h4 class=\"vendor-subhead\">Turns per day by the model in recorded calls</h4>\n");
        html.Append("    <div class=\"legend\">");
        foreach (var label in dashboard.MixLabels)
        {
            html.Append($"<span class=\"legend-item\"><span class=\"swatch\" style=\"background:{Color(dashboard, label)}\"></span>{Encode(label)}</span>");
        }

        html.Append("</div>\n");

        var summary = $"Stacked columns, one per UTC day from {dashboard.DayMix[0].Day:yyyy-MM-dd} to {dashboard.DayMix[^1].Day:yyyy-MM-dd}, of turns by the model in their recorded calls; the busiest day has {Number(dashboard.DayMix.Max(d => d.Total))}.";
        html.Append($"    <svg class=\"daymix\" viewBox=\"0 0 {width} {height}\" role=\"img\" aria-label=\"{Encode(summary)}\">\n");
        foreach (var tick in new[] { 0, max / 2, max })
        {
            var y = baseline - (double)tick / max * plotHeight;
            html.Append($"      <line class=\"grid\" x1=\"{left}\" x2=\"{width - right}\" y1=\"{F(y)}\" y2=\"{F(y)}\"/>\n");
            html.Append($"      <text class=\"axis\" x=\"{left - 6}\" y=\"{F(y + 4)}\" text-anchor=\"end\">{Number(tick)}</text>\n");
        }

        var labelEvery = (int)Math.Ceiling(dashboard.DayMix.Count / 8.0);
        for (var i = 0; i < dashboard.DayMix.Count; i++)
        {
            var day = dashboard.DayMix[i];
            var x = left + slot * i + (slot - thickness) / 2;
            var tooltip = new StringBuilder($"{day.Day:yyyy-MM-dd}: {Number(day.Total)} turn(s)");
            var segments = dashboard.MixLabels.Where(l => day.Counts.GetValueOrDefault(l) > 0).ToList();
            foreach (var l in segments)
            {
                tooltip.Append($"\n{l}: {Number(day.Counts[l])}");
            }

            html.Append($"      <g tabindex=\"0\" role=\"img\" aria-label=\"{Encode(tooltip.ToString().Replace('\n', ';'))}\"><title>{Encode(tooltip.ToString())}</title>\n");
            double used = 0;
            for (var s = 0; s < segments.Count; s++)
            {
                var count = day.Counts[segments[s]];
                var px = (double)count / max * plotHeight;
                var y0 = baseline - used - px;
                var isTop = s == segments.Count - 1;
                var isBottom = s == 0;
                var y = y0 + (isTop ? 0 : 1);
                var h = Math.Max(px - (isTop ? 0 : 1) - (isBottom ? 0 : 1), 1);
                html.Append("        ").Append(isTop && h >= 5
                    ? RoundedTop(x, y, thickness, h, Color(dashboard, segments[s]))
                    : $"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(thickness)}\" height=\"{F(h)}\" fill=\"{Color(dashboard, segments[s])}\"/>").Append('\n');
                used += px;
            }

            html.Append("      </g>\n");
            if (i % labelEvery == 0 || i == dashboard.DayMix.Count - 1)
            {
                html.Append($"      <text class=\"axis\" x=\"{F(x + thickness / 2)}\" y=\"{height - 8}\" text-anchor=\"middle\">{day.Day:MM-dd}</text>\n");
            }
        }

        html.Append($"      <line class=\"baseline\" x1=\"{left}\" x2=\"{width - right}\" y1=\"{baseline}\" y2=\"{baseline}\"/>\n");
        html.Append("    </svg>\n");

        html.Append("    <details class=\"mix-table\"><summary>Show these numbers as a table</summary>\n      <div class=\"table-scroll\">\n        <table>\n          <thead>\n            <tr><th>Day (UTC)</th>");
        foreach (var label in dashboard.MixLabels)
        {
            html.Append($"<th class=\"figure\">{Encode(label)}</th>");
        }

        html.Append("<th class=\"figure\">Turns</th></tr>\n          </thead>\n          <tbody>\n");
        foreach (var day in dashboard.DayMix)
        {
            html.Append($"            <tr><th scope=\"row\">{day.Day:yyyy-MM-dd}</th>");
            foreach (var label in dashboard.MixLabels)
            {
                var count = day.Counts.GetValueOrDefault(label);
                html.Append(count == 0 ? "<td class=\"figure muted-dash\">-</td>" : $"<td class=\"figure tabular\">{Number(count)}</td>");
            }

            html.Append($"<td class=\"figure tabular\">{Number(day.Total)}</td></tr>\n");
        }

        html.Append("          </tbody>\n        </table>\n      </div>\n    </details>\n");
    }

    // A column with a square foot and a 4px rounded end, as the chart marks specify.
    private static string RoundedTop(double x, double y, double w, double h, string fill)
    {
        var r = Math.Min(4, Math.Min(h / 2, w / 2));
        return $"<path d=\"M{F(x)},{F(y + h)} L{F(x)},{F(y + r)} Q{F(x)},{F(y)} {F(x + r)},{F(y)} L{F(x + w - r)},{F(y)} Q{F(x + w)},{F(y)} {F(x + w)},{F(y + r)} L{F(x + w)},{F(y + h)} Z\" fill=\"{fill}\"/>";
    }

    private static int NiceMax(int max)
    {
        var pow = 1;
        while (pow * 10 <= Math.Max(max, 1))
        {
            pow *= 10;
        }

        foreach (var factor in new[] { 2, 4, 6, 8, 10 })
        {
            if (factor * pow >= max)
            {
                return factor * pow;
            }
        }

        return 10 * pow;
    }

    private static string Color(TurnDashboard dashboard, string label)
    {
        var index = dashboard.NamedModels.ToList().IndexOf(label);
        return index >= 0 ? $"var(--series-{index + 1})"
            : label == TurnDashboard.SeveralModels ? "var(--s-several)"
            : label == TurnDashboard.OtherLabel ? "var(--s-other)"
            : "var(--s-none)";
    }

    private static string Swatch(TurnDashboard dashboard, string label) =>
        $"<span class=\"swatch\" style=\"background:{Color(dashboard, label)}\"></span>";

    private static string Number(int value) => value.ToString("N0", Culture);

    private static string Number(long value) => value.ToString("N0", Culture);

    private static string Percent(int part, int whole) => whole == 0 ? "-" : (100.0 * part / whole).ToString("0.#", Culture) + "%";

    private static string Seconds(double? value) => value is { } v ? v.ToString("0.0", Culture) + " s" : "-";

    private static string Average(double? value) => value is { } v ? Math.Round(v).ToString("N0", Culture) : "-";

    private static string F(double value) => value.ToString("0.##", Culture);

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
