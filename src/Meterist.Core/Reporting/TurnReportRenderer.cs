using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Meterist.Core.Models;

namespace Meterist.Core.Reporting;

/// <summary>Everything the evaluator report shows. The turns carry user identities and, when stored, prompt text.</summary>
public sealed class TurnReportData
{
    public required string TenantId { get; init; }

    public required string VendorName { get; init; }

    public required DateTime Since { get; init; }

    public required DateTime Until { get; init; }

    public required IReadOnlyList<AssistantTurn> Turns { get; init; }

    public required DateTime GeneratedAt { get; init; }

    /// <summary>Show the stored prompt text. When false no prompt appears anywhere in the report.</summary>
    public bool IncludePrompts { get; init; } = true;

    /// <summary>A link to the turn's trace in the vendor's console, or null. Only an <c>https://console.cloud.google.com/</c> address is ever rendered.</summary>
    public Func<AssistantTurn, string?>? TraceLink { get; init; }

    /// <summary>A link to the turn's raw log entry in the vendor's console, or null. Only an <c>https://console.cloud.google.com/</c> address is ever rendered.</summary>
    public Func<AssistantTurn, string?>? LogLink { get; init; }

    /// <summary>A line saying which turns were chosen (a user, a run label), or null.</summary>
    public string? FilterDescription { get; init; }
}

/// <summary>
/// The evaluator's HTML report: for each assistant turn in a window, what was asked (when stored), which mode chose the model, the
/// model the log recorded, the models that ran with the tokens of each call, and links to the raw trace and log entry, plus a summary
/// by model and mode. It is a separate report from the client spend report, because it holds <b>user identities and prompt text</b>:
/// it is written under the git-ignored <c>artifacts/</c> folder, shown with a banner that says so, and never feeds the client report.
/// Everything is HTML-encoded, a prompt included, and a link is only rendered for a Google Cloud console address. Times are UTC.
/// </summary>
public static class TurnReportRenderer
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private const string ConsolePrefix = "https://console.cloud.google.com/";

    public static string Render(TurnReportData data)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        html.Append("<title>Model selection evaluation — Meterist</title>\n<style>\n").Append(ReportStyles.Css).Append('\n').Append(TurnReportAssets.Css).Append("\n</style>\n</head>\n<body>\n");
        html.Append("<div class=\"page\">\n\n");

        html.Append("""
              <header class="masthead">
                <div class="masthead-top">
                  <span class="wordmark">Meterist — Model Selection Evaluation</span>
                  <span class="draft-chip">Evaluation data · Not billing</span>
                </div>
                <h1>Which model answered which prompt</h1>

            """);
        html.Append("    <div class=\"masthead-meta\">\n");
        html.Append($"      <span>Tenant: {Encode(data.TenantId)}</span>\n");
        html.Append($"      <span>Vendor: {Encode(data.VendorName)}</span>\n");
        html.Append($"      <span>Window: {Utc(data.Since)} to {Utc(data.Until)} UTC</span>\n");
        if (!string.IsNullOrWhiteSpace(data.FilterDescription))
        {
            html.Append($"      <span>{Encode(data.FilterDescription)}</span>\n");
        }

        html.Append("    </div>\n");
        html.Append($"    <div class=\"generated-at\">Generated {data.GeneratedAt.ToString("MMM d, yyyy 'at' h:mm tt", Culture)} UTC. All times are UTC.</div>\n");
        html.Append("  </header>\n\n");

        html.Append("  <p class=\"privacy-banner\"><b>This report holds user identities");
        html.Append(data.IncludePrompts ? " and the prompt text of the turns below" : string.Empty);
        html.Append(".</b> It is personal data for the evaluation team: keep it under the git-ignored <code>artifacts/</code> folder and do not commit or share it. Responses are never stored by Meterist (only their length, to compare with the recorded tokens); use the trace and log links, or your own tools, to see them.</p>\n\n");

        if (data.Turns.Count > 0)
        {
            html.Append(TurnDashboardRenderer.Render(TurnDashboard.Build(data.Turns)));
        }

        var summary = ModelUsageSummarizer.Summarize(data.TenantId, data.Turns);
        html.Append("  <section>\n    <div class=\"eyebrow\">Summary</div>\n    <h2>Which models answered</h2>\n");
        ModelUsageTables.Append(html, summary);
        AppendRunLabels(html, data.Turns);
        html.Append("  </section>\n\n");

        AppendTurns(html, data);

        html.Append("</div>\n");
        if (data.Turns.Count > 0)
        {
            html.Append("<script>\n").Append(TurnReportAssets.Script).Append("\n</script>\n");
        }

        html.Append("</body>\n</html>\n");
        return html.ToString();
    }

    private static void AppendRunLabels(StringBuilder html, IReadOnlyList<AssistantTurn> turns)
    {
        var labels = turns
            .GroupBy(t => string.IsNullOrWhiteSpace(t.RunLabel) ? null : t.RunLabel)
            .Where(g => g.Key is not null)
            .OrderBy(g => g.Min(t => t.OccurredAt))
            .ToList();
        if (labels.Count == 0)
        {
            return;
        }

        html.Append("    <h4 class=\"vendor-subhead\">Run labels</h4>\n    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>Run</th><th class=\"figure\">Turns</th><th>From (UTC)</th><th>To (UTC)</th></tr>\n        </thead>\n        <tbody>\n");
        foreach (var group in labels)
        {
            html.Append($"          <tr><th scope=\"row\">{Encode(group.Key!)}</th><td class=\"figure tabular\">{group.Count().ToString("N0", Culture)}</td><td>{Utc(group.Min(t => t.OccurredAt))}</td><td>{Utc(group.Max(t => t.OccurredAt))}</td></tr>\n");
        }

        var unlabelled = turns.Count(t => string.IsNullOrWhiteSpace(t.RunLabel));
        if (unlabelled > 0)
        {
            html.Append($"          <tr><th scope=\"row\"><i>no label</i></th><td class=\"figure tabular\">{unlabelled.ToString("N0", Culture)}</td><td></td><td></td></tr>\n");
        }

        html.Append("        </tbody>\n      </table>\n    </div>\n");
    }

    /// <summary>With more turns than this the per-user groups start collapsed, so a large report opens quickly; the index links to each user.</summary>
    private const int OpenGroupsUpTo = 500;

    private const string UnknownUser = "(unknown)";

    private static void AppendTurns(StringBuilder html, TurnReportData data)
    {
        html.Append("  <section>\n    <div class=\"eyebrow\">The turns</div>\n    <h2>Each prompt and the models that answered it</h2>\n");
        html.Append("    <p class=\"audit-intro\">Grouped by user, then by day (UTC), oldest first within each day; click a column heading to sort a day, and the arrow at the start of a row to see the turn's timeline. <b>Time</b> is when the audit log wrote the turn, which is when it finished; the line under it is when the trace says it started. <b>Audit-log model</b> is the model field of the vendor's audit log entry for the turn; <b>Models in recorded calls</b> are the model calls Cloud Trace recorded, one per line in order, with each call's input and output tokens. The two are separate records and can differ (see the dashboard), and the line under Seconds is the share of the turn's length that lies inside the recorded calls. A turn with no model-call data shows <i>no model-call data</i>: the log has the turn (user, mode, model) but Cloud Trace had no trace with a model-call span for it, so its calls and tokens are unknown, not zero.</p>\n");

        if (data.Turns.Count == 0)
        {
            html.Append("    <p class=\"small-note\">No turns are stored for this window.</p>\n  </section>\n\n");
            return;
        }

        if (data.IncludePrompts && data.Turns.All(t => string.IsNullOrEmpty(t.PromptText)))
        {
            html.Append("    <p class=\"small-note\">No prompt text is stored for any of these turns. Prompts are kept only when the tenant's credential has <code>PromptCapture</code> on at the time of the pull (test tenants only); pull the window again after turning it on to fill them in.</p>\n");
        }

        html.Append("    <noscript><p class=\"small-note\">The filters, sorting and timelines need JavaScript. This file has no external script: it is all in the page.</p></noscript>\n");

        var users = data.Turns
            .GroupBy(t => string.IsNullOrWhiteSpace(t.UserId) ? UnknownUser : t.UserId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key == UnknownUser ? 1 : 0)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AppendFilterBar(html, data, users.Select(g => g.Key).ToList());
        html.Append("    <div id=\"turns-root\">\n");
        AppendUserIndex(html, users);

        var open = data.Turns.Count <= OpenGroupsUpTo ? " open" : string.Empty;
        for (var i = 0; i < users.Count; i++)
        {
            var turns = users[i].ToList();
            var conversations = NumberConversations(turns);
            var days = turns
                .GroupBy(t => DateOnly.FromDateTime(t.OccurredAt))
                .OrderBy(g => g.Key)
                .ToList();

            html.Append($"    <details class=\"user-group\" id=\"user-{(i + 1).ToString(Culture)}\" data-user=\"{Encode(users[i].Key)}\"{open}>\n");
            html.Append($"      <summary><b>{Encode(users[i].Key)}</b> &mdash; <span class=\"g-stats\">{turns.Count.ToString("N0", Culture)} turn(s) on {days.Count.ToString("N0", Culture)} day(s){(conversations.Count > 0 ? $" in {conversations.Count.ToString("N0", Culture)} conversation(s)" : string.Empty)}</span></summary>\n");

            foreach (var day in days)
            {
                var dayTurns = day.OrderBy(t => t.OccurredAt).ThenBy(t => t.TraceId, StringComparer.Ordinal).ToList();
                html.Append("      <div class=\"day-block\">\n");
                html.Append($"      <h4 class=\"vendor-subhead\">{Encode(day.Key.ToString("yyyy-MM-dd", Culture))} &mdash; <span class=\"d-count\">{dayTurns.Count.ToString("N0", Culture)}</span> turn(s)</h4>\n");
                html.Append("      <div class=\"table-scroll\">\n        <table>\n          <thead>\n            <tr>\n              <th><button type=\"button\" class=\"sort\" data-key=\"time\" data-dir=\"asc\">Time (UTC)</button></th>\n              <th>Conversation</th>\n              <th>Mode</th>\n              <th title=\"The model field of the vendor's audit log entry for the turn (described by the vendor as the model the assistant ran)\">Audit-log model</th>\n              <th title=\"The models named in the model-call spans Cloud Trace recorded for the turn, one line per call. These can differ from the audit-log model, and a turn can spend most of its time outside any recorded call\">Models in recorded calls</th>\n              <th class=\"figure\"><button type=\"button\" class=\"sort\" data-key=\"in\">Tokens in / out</button></th>\n              <th class=\"figure\"><button type=\"button\" class=\"sort\" data-key=\"secs\">Seconds</button></th>\n              <th>State</th>\n              <th>Run</th>\n              <th>Prompt</th>\n              <th>Raw records</th>\n            </tr>\n          </thead>\n");
                foreach (var turn in dayTurns)
                {
                    AppendTurn(html, turn, users[i].Key, data, conversations);
                }

                html.Append("        </table>\n      </div>\n      </div>\n");
            }

            html.Append("    </details>\n");
        }

        html.Append("    </div>\n  </section>\n\n");
    }

    private static void AppendFilterBar(StringBuilder html, TurnReportData data, IReadOnlyList<string> users)
    {
        static string Options(IEnumerable<string> values, string all) =>
            $"<option value=\"\">{WebUtility.HtmlEncode(all)}</option>" + string.Concat(values.Select(v => $"<option value=\"{WebUtility.HtmlEncode(v)}\">{WebUtility.HtmlEncode(v)}</option>"));

        var models = data.Turns.Select(TurnDashboard.RanLabel).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal);
        var modes = data.Turns.Select(t => t.SelectionMode.ToString()).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal);
        var states = data.Turns.Select(t => t.AnswerState ?? "-").Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal);
        var runs = data.Turns.Where(t => !string.IsNullOrWhiteSpace(t.RunLabel)).Select(t => t.RunLabel!).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal);

        // The calendar days (UTC) the report covers: the date inputs offer nothing outside them.
        var first = data.Turns.Min(t => t.OccurredAt).ToString("yyyy-MM-dd", Culture);
        var last = data.Turns.Max(t => t.OccurredAt).ToString("yyyy-MM-dd", Culture);

        html.Append("    <div class=\"filter-bar\" role=\"search\">\n");
        html.Append("      <label>Search<input type=\"search\" id=\"f-search\" placeholder=\"prompt, model, user, run\" autocomplete=\"off\"></label>\n");
        html.Append($"      <label>User<select id=\"f-user\">{Options(users, "All users")}</select></label>\n");
        html.Append($"      <label>Model in recorded calls<select id=\"f-model\">{Options(models, "Any model")}</select></label>\n");
        html.Append($"      <label>Mode<select id=\"f-mode\">{Options(modes, "Any mode")}</select></label>\n");
        html.Append($"      <label>State<select id=\"f-state\">{Options(states, "Any state")}</select></label>\n");
        html.Append($"      <label>Run<select id=\"f-run\">{Options(runs, "Any run")}</select></label>\n");
        html.Append($"      <label>From (UTC date)<input type=\"date\" id=\"f-from\" min=\"{first}\" max=\"{last}\"></label>\n");
        html.Append($"      <label>To (UTC date)<input type=\"date\" id=\"f-to\" min=\"{first}\" max=\"{last}\"></label>\n");
        html.Append("      <label class=\"check\"><input type=\"checkbox\" id=\"f-short\"> Only turns whose recorded output is below the reply's size</label>\n");
        html.Append("      <label class=\"check\"><input type=\"checkbox\" id=\"f-differs\"> Only turns whose recorded calls used a different model than the audit log</label>\n");
        html.Append("      <label class=\"check\"><input type=\"checkbox\" id=\"f-thin\"> Only thin traces (a single recorded step)</label>\n");
        html.Append("      <button type=\"button\" id=\"f-clear\">Clear</button>\n");
        html.Append($"      <span class=\"filter-status\" id=\"f-status\" role=\"status\" aria-live=\"polite\">Showing {data.Turns.Count.ToString("N0", Culture)} of {data.Turns.Count.ToString("N0", Culture)} turns</span>\n");
        html.Append("    </div>\n");
    }

    private static void AppendUserIndex(StringBuilder html, IReadOnlyList<IGrouping<string, AssistantTurn>> users)
    {
        html.Append("    <h4 class=\"vendor-subhead\">Users <span class=\"muted-dash\">(follows the filters)</span></h4>\n    <div class=\"table-scroll\">\n      <table>\n        <thead>\n          <tr><th>User</th><th class=\"figure\">Turns</th><th class=\"figure\">Days</th><th class=\"figure\">Conversations</th><th>First (UTC)</th><th>Last (UTC)</th></tr>\n        </thead>\n        <tbody>\n");
        for (var i = 0; i < users.Count; i++)
        {
            var turns = users[i];
            html.Append(
                $"          <tr data-user-row=\"{Encode(users[i].Key)}\"><th scope=\"row\"><a href=\"#user-{(i + 1).ToString(Culture)}\">{Encode(users[i].Key)}</a></th>"
                + $"<td class=\"figure tabular u-turns\">{turns.Count().ToString("N0", Culture)}</td>"
                + $"<td class=\"figure tabular u-days\">{turns.Select(t => DateOnly.FromDateTime(t.OccurredAt)).Distinct().Count().ToString("N0", Culture)}</td>"
                + $"<td class=\"figure tabular u-convs\">{(NumberConversations(turns.ToList()).Count is var c and > 0 ? c.ToString("N0", Culture) : "-")}</td>"
                + $"<td class=\"u-first\">{Utc(turns.Min(t => t.OccurredAt))}</td><td class=\"u-last\">{Utc(turns.Max(t => t.OccurredAt))}</td></tr>\n");
        }

        html.Append("        </tbody>\n      </table>\n    </div>\n");
    }

    // A user's conversations, numbered C1, C2, ... by the time of their first turn, so a short label is never ambiguous the way a cut-off id could be.
    private static Dictionary<string, string> NumberConversations(IReadOnlyList<AssistantTurn> turns)
    {
        var numbered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in turns
            .Where(t => !string.IsNullOrEmpty(t.ConversationId))
            .GroupBy(t => t.ConversationId!, StringComparer.Ordinal)
            .OrderBy(g => g.Min(t => t.OccurredAt))
            .ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            numbered[group.Key] = "C" + (numbered.Count + 1).ToString(Culture);
        }

        return numbered;
    }

    private static void AppendTurn(StringBuilder html, AssistantTurn turn, string user, TurnReportData data, IReadOnlyDictionary<string, string> conversations)
    {
        var (stepsJson, totalMs) = TimelineData(turn);
        var ran = TurnDashboard.RanLabel(turn);
        html.Append("        <tbody class=\"turn\"")
            .Append($" data-user=\"{Encode(user)}\" data-model=\"{Encode(ran)}\" data-mode=\"{Encode(turn.SelectionMode.ToString())}\" data-state=\"{Encode(turn.AnswerState ?? "-")}\"")
            .Append($" data-run=\"{Encode(turn.RunLabel ?? string.Empty)}\" data-differs=\"{(TurnDashboard.Differs(turn) ? "1" : "0")}\" data-conv=\"{Encode(turn.ConversationId ?? string.Empty)}\" data-short=\"{(TurnDashboard.RecordedOutputCoversReply(turn) == false ? "1" : "0")}\" data-thin=\"{(TurnDashboard.IsThinTrace(turn) ? "1" : "0")}\"")
            .Append($" data-time=\"{new DateTimeOffset(DateTime.SpecifyKind(turn.OccurredAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds().ToString(Culture)}\"")
            .Append($" data-secs=\"{(turn.DurationMs ?? -1).ToString(Culture)}\" data-in=\"{(turn.Traced ? turn.InputTokens : -1).ToString(Culture)}\"")
            .Append($" data-total=\"{totalMs.ToString(Culture)}\" data-steps=\"{Encode(stepsJson)}\">\n");
        html.Append("          <tr>\n");
        html.Append($"            <td class=\"tabular time-cell\"><button type=\"button\" class=\"tl-toggle\" aria-expanded=\"false\" aria-label=\"Show this turn's timeline\" title=\"Show this turn's timeline\">&#9656;</button>{Encode(turn.OccurredAt.ToString("HH:mm:ss", Culture))}{StartedLine(turn)}</td>\n");
        html.Append(turn.ConversationId is { } conversation && conversations.TryGetValue(conversation, out var label)
            ? $"            <td title=\"{Encode(conversation)}\">{Encode(label)}</td>\n"
            : "            <td><span class=\"muted-dash\">-</span></td>\n");
        html.Append($"            <td>{Encode(turn.SelectionMode.ToString())}</td>\n");
        html.Append($"            <td class=\"logged\">{Encode(turn.AuditModel ?? "-")}{(turn.RequestedModel is { } req ? $"<br><span class=\"muted-dash\">asked for {Encode(req)}</span>" : string.Empty)}</td>\n");
        html.Append($"            <td class=\"chain\">{Chain(turn)}</td>\n");
        html.Append(turn.Traced
            ? $"            <td class=\"figure tabular\">{turn.InputTokens.ToString("N0", Culture)} / {turn.OutputTokens.ToString("N0", Culture)}{ReplyLine(turn)}</td>\n"
            : "            <td class=\"figure\">-</td>\n");
        html.Append($"            <td class=\"figure tabular\">{(turn.DurationMs is { } ms ? (ms / 1000.0).ToString("0.0", Culture) : "-")}{ShareLine(turn)}</td>\n");
        html.Append($"            <td>{Encode(turn.AnswerState ?? "-")}</td>\n");
        html.Append($"            <td>{Encode(turn.RunLabel ?? string.Empty)}</td>\n");
        html.Append("            <td>").Append(PromptCell(turn, data.IncludePrompts)).Append("</td>\n");
        html.Append("            <td>").Append(Links(turn, data)).Append("</td>\n");
        html.Append("          </tr>\n");
        html.Append("          <tr class=\"timeline-row\" hidden><td colspan=\"11\"><div class=\"timeline\"></div></td></tr>\n");
        html.Append("        </tbody>\n");
    }

    /// <summary>
    /// The turn's steps as compact JSON for the timeline the page draws on demand: one array per step of kind code, name, start offset in
    /// milliseconds from the start of the turn (-1 when unknown), length in milliseconds (-1 when unknown), input and output tokens and the
    /// finish reason. Names and counts only, never content; the page puts every value in as text.
    /// </summary>
    public static (string Json, long TotalMs) TimelineData(AssistantTurn turn)
    {
        var steps = turn.Steps.OrderBy(s => s.Ordinal).ToList();
        var origin = turn.StartedAt ?? steps.Where(s => s.StartedAt is not null).Select(s => s.StartedAt).Min();
        long total = Math.Max(turn.DurationMs ?? 0, 0);
        var rows = new List<object?[]>();
        foreach (var step in steps)
        {
            long start = step.StartedAt is { } at && origin is { } o ? Math.Max((long)(at - o).TotalMilliseconds, 0) : -1;
            long length = step.DurationMs is { } d && d >= 0 ? d : -1;
            if (start >= 0 && length >= 0)
            {
                total = Math.Max(total, start + length);
            }

            var kind = step.Kind switch
            {
                TurnStepKind.GenerateContent => "m",
                TurnStepKind.ExecuteTool => "t",
                TurnStepKind.InvokeConnector => "c",
                TurnStepKind.Search => "s",
                _ => "o",
            };
            rows.Add([kind, step.Name, start, length, step.InputTokens, step.OutputTokens, step.FinishReason]);
        }

        return (JsonSerializer.Serialize(rows), Math.Max(total, 1));
    }

    // The audit log writes a turn when it ends; the trace knows when it began. Shown only when they are more than two seconds apart.
    private static string StartedLine(AssistantTurn turn) =>
        turn.StartedAt is { } started && (turn.OccurredAt - started).TotalSeconds > 2
            ? $"<br><span class=\"muted-dash\" title=\"When the trace says the turn started; the time above is when the audit log wrote it\">started {Encode(started.ToString("HH:mm:ss", Culture))}</span>"
            : string.Empty;

    // The reply's estimated size under the recorded tokens, and a flag when the recorded output is smaller than it: the recorded calls probably did not write the answer.
    private static string ReplyLine(AssistantTurn turn)
    {
        if (turn.ReplyTokenEstimate() is not { } estimate || estimate <= 0)
        {
            return string.Empty;
        }

        var below = TurnDashboard.RecordedOutputCoversReply(turn) == false;
        return $"<br><span class=\"{(below ? "short" : "muted-dash")}\" title=\"The reply's length divided by 4, an estimate of its tokens, against the output tokens of the recorded calls{(below ? ". The recorded output is smaller, so the recorded calls probably did not write the answer" : string.Empty)}\">reply ≈ {Math.Round(estimate).ToString("N0", Culture)} tok{(below ? " · more than recorded" : string.Empty)}</span>";
    }

    private static string ShareLine(AssistantTurn turn) =>
        TurnDashboard.ModelCallShare(turn) is { } share
            ? $"<br><span class=\"muted-dash\" title=\"The share of the turn's length that lies inside its recorded model calls\">{(share * 100).ToString("0", Culture)}% in model calls</span>"
            : string.Empty;

    // How a call ended is shown only when it did not simply stop, since a plain "stop" on every call is noise; the CSV has every one.
    private static string Ended(AssistantTurnStep step) =>
        string.IsNullOrEmpty(step.FinishReason) || string.Equals(step.FinishReason, "stop", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $", ended: {Encode(step.FinishReason)}";

    private static string Chain(AssistantTurn turn)
    {
        if (!turn.Traced)
        {
            return "<span class=\"muted-dash\">no model-call data</span>";
        }

        var calls = turn.Steps.Where(s => s.Kind == TurnStepKind.GenerateContent).OrderBy(s => s.Ordinal).ToList();
        var thin = TurnDashboard.IsThinTrace(turn)
            ? "<div><span class=\"thin-tag\" title=\"The trace holds a single recorded step, one model call and nothing else, so the call that wrote the answer may not be among the recorded ones\">thin trace</span></div>"
            : string.Empty;
        var chain = calls.Count == 0
            ? "<span class=\"muted-dash\">no model call</span>"
            // One call to a line, in the order they ran: a long chain makes the cell taller, never wider.
            : string.Concat(calls.Select(s =>
                "<div class=\"call\">" + Encode(s.Name) + (s.InputTokens is { } i && s.OutputTokens is { } o
                    ? $" <span class=\"muted-dash\">({i.ToString("N0", Culture)}/{o.ToString("N0", Culture)}{Ended(s)})</span>"
                    : string.Empty) + "</div>")) + thin;

        var others = turn.Steps.Where(s => s.Kind != TurnStepKind.GenerateContent).OrderBy(s => s.Ordinal).ToList();
        if (others.Count == 0)
        {
            return chain;
        }

        return chain
            + $"<details><summary>{others.Count.ToString(Culture)} other step(s)</summary>"
            + string.Join("<br>", others.Select(s => Encode($"{s.Kind}: {s.Name}")))
            + "</details>";
    }

    private static string PromptCell(AssistantTurn turn, bool includePrompts)
    {
        if (!includePrompts)
        {
            return "<span class=\"muted-dash\">hidden</span>";
        }

        return string.IsNullOrEmpty(turn.PromptText)
            ? "<span class=\"muted-dash\">not stored</span>"
            : $"<div class=\"prompt\">{Encode(turn.PromptText)}</div>";
    }

    private static string Links(AssistantTurn turn, TurnReportData data)
    {
        var parts = new List<string>();
        if (SafeLink(data.TraceLink?.Invoke(turn)) is { } trace)
        {
            parts.Add($"<a href=\"{Encode(trace)}\" target=\"_blank\" rel=\"noopener noreferrer\">trace</a>");
        }

        if (SafeLink(data.LogLink?.Invoke(turn)) is { } log)
        {
            parts.Add($"<a href=\"{Encode(log)}\" target=\"_blank\" rel=\"noopener noreferrer\">log entry</a>");
        }

        return parts.Count == 0 ? "<span class=\"muted-dash\">-</span>" : string.Join(" · ", parts);
    }

    // A link goes into the page only if it is a Google Cloud console address: nothing else a source could hand back is trusted as a URL.
    private static string? SafeLink(string? url) =>
        url is not null && url.StartsWith(ConsolePrefix, StringComparison.Ordinal) && Uri.IsWellFormedUriString(url, UriKind.Absolute) ? url : null;

    private static string Utc(DateTime value) => value.ToString("yyyy-MM-dd HH:mm", Culture);

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
